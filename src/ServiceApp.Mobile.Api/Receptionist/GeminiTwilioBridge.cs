using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using Twilio;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace RoyalApps.Areas.api.Receptionist
{
    /// <summary>
    /// Real-time bidirectional audio bridge between Twilio Media Streams (G.711 mu-law 8kHz)
    /// and Gemini 4 Live API (PCM16 8kHz input / PCM16 24kHz output -> downsampled to mu-law 8kHz).
    /// Runs inside the ASP.NET Core WebSocket endpoint hosted by the existing .NET 10 Linux ECS/Fargate mobile API.
    /// </summary>
    public sealed class GeminiTwilioBridge
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        private readonly WebSocket _twilioWs;
        private readonly List<ReceptionistTranscriptLineDto> _transcript = new List<ReceptionistTranscriptLineDto>();
        private readonly object _transcriptLock = new object();

        private string _streamSid;
        private string _callSid;
        private string _tenantId;
        private string _callerPhone;
        private string _callerName;
        private string _serviceName;
        private string _calendarNote;
        private string _callStatus = "answered";
        private DateTime _startedUtc = DateTime.UtcNow;

        public GeminiTwilioBridge(WebSocket twilioWs)
        {
            _twilioWs = twilioWs;
        }

        public async Task RunAsync()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var apiKey = GeminiLiveHelper.GetGeminiApiKey();
            if (string.IsNullOrEmpty(apiKey))
            {
                Log.Error("GeminiTwilioBridge: GEMINI_API_KEY is missing.");
                return;
            }

            using (var geminiWs = new ClientWebSocket())
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(14)))
            {
                var geminiUri = new Uri(GeminiLiveHelper.LiveWebSocketBaseUrl + "?key=" + Uri.EscapeDataString(apiKey));
                await geminiWs.ConnectAsync(geminiUri, cts.Token).ConfigureAwait(false);

                var twilioReady = new TaskCompletionSource<bool>();
                var twilioLoop = Task.Run(() => PumpTwilioToGeminiAsync(geminiWs, twilioReady, cts));
                var geminiLoop = Task.Run(() => PumpGeminiToTwilioAsync(geminiWs, twilioReady, cts));

                await Task.WhenAny(twilioLoop, geminiLoop).ConfigureAwait(false);
                cts.Cancel();

                try { await Task.WhenAll(twilioLoop, geminiLoop).ConfigureAwait(false); } catch { }

                try
                {
                    if (geminiWs.State == WebSocketState.Open)
                        await geminiWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "call ended", CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }

            PersistCompletedCall();
        }

        private async Task PumpTwilioToGeminiAsync(ClientWebSocket geminiWs, TaskCompletionSource<bool> twilioReady, CancellationTokenSource cts)
        {
            var buffer = new byte[32768];
            var setupSent = false;

            while (_twilioWs.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                string raw;
                try
                {
                    raw = await GeminiLiveHelper.ReceiveTextMessageAsync(_twilioWs, buffer, cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                if (raw == null) break;

                JObject msg;
                try { msg = JObject.Parse(raw); }
                catch { continue; }

                var ev = (string)msg["event"];
                if (ev == "start")
                {
                    var start = msg["start"] as JObject;
                    _streamSid = start != null ? (string)start["streamSid"] : null;
                    _callSid = start != null ? (string)start["callSid"] : null;
                    var custom = start != null ? start["customParameters"] as JObject : null;
                    if (custom != null)
                    {
                        _tenantId = (string)custom["tenantId"];
                        _callerPhone = (string)custom["callerPhone"];
                    }

                    // Never guess a tenant or fall back to another customer's config.
                    // TwiML must supply tenantId as a Stream Parameter.
                    if (string.IsNullOrWhiteSpace(_tenantId))
                    {
                        Log.Error("GeminiTwilioBridge: Twilio stream started without tenantId; refusing unscoped call.");
                        cts.Cancel();
                        break;
                    }
                    var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                    if (tenant == null)
                    {
                        Log.Error("GeminiTwilioBridge: Unknown tenant {0}; refusing call.", _tenantId);
                        cts.Cancel();
                        break;
                    }
                    var cfg = tenant.Config ?? ReceptionistConfigDto.CreateDefault();

                    if (!setupSent)
                    {
                        setupSent = true;
                        var setup = GeminiLiveHelper.BuildLiveSetupPayload(cfg, true);
                        await GeminiLiveHelper.SendJsonAsync(geminiWs, setup, cts.Token).ConfigureAwait(false);
                        twilioReady.TrySetResult(true);
                    }
                }
                else if (ev == "media" && setupSent && geminiWs.State == WebSocketState.Open)
                {
                    var media = msg["media"] as JObject;
                    var payloadB64 = media != null ? (string)media["payload"] : null;
                    if (string.IsNullOrEmpty(payloadB64)) continue;

                    // Convert Twilio G.711 mu-law 8kHz -> PCM16 8kHz (natively supported by gemini-4-live telephony VAD)
                    var mulawBytes = Convert.FromBase64String(payloadB64);
                    var pcm8k = MuLawToPcm16(mulawBytes);

                    var realtimeMsg = new JObject
                    {
                        ["realtimeInput"] = new JObject
                        {
                            ["audio"] = new JObject
                            {
                                ["data"] = Convert.ToBase64String(pcm8k),
                                ["mimeType"] = "audio/pcm;rate=8000"
                            }
                        }
                    };
                    await GeminiLiveHelper.SendJsonAsync(geminiWs, realtimeMsg, cts.Token).ConfigureAwait(false);
                }
                else if (ev == "stop")
                {
                    break;
                }
            }
            twilioReady.TrySetResult(false);
        }

        private async Task PumpGeminiToTwilioAsync(ClientWebSocket geminiWs, TaskCompletionSource<bool> twilioReady, CancellationTokenSource cts)
        {
            var ready = await twilioReady.Task.ConfigureAwait(false);
            if (!ready) return;

            var buffer = new byte[65536];
            var greetingTriggered = false;

            while (geminiWs.State == WebSocketState.Open && _twilioWs.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                string raw;
                try
                {
                    raw = await GeminiLiveHelper.ReceiveTextMessageAsync(geminiWs, buffer, cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                if (raw == null) break;

                JObject msg;
                try { msg = JObject.Parse(raw); }
                catch { continue; }

                // Once Gemini setup finishes, prompt Sofia to greet the caller immediately
                if (!greetingTriggered && msg["setupComplete"] != null)
                {
                    greetingTriggered = true;
                    var greetTrigger = new JObject
                    {
                        ["realtimeInput"] = new JObject
                        {
                            ["text"] = "The phone just connected. Greet the caller warmly now."
                        }
                    };
                    await GeminiLiveHelper.SendJsonAsync(geminiWs, greetTrigger, cts.Token).ConfigureAwait(false);
                    continue;
                }

                // Handle Function Calling (create_booking, request_callback, transfer_to_owner)
                var toolCall = msg["toolCall"] as JObject;
                if (toolCall != null)
                {
                    await HandleToolCallsAsync(geminiWs, toolCall, cts.Token).ConfigureAwait(false);
                }

                var serverContent = msg["serverContent"] as JObject;
                if (serverContent == null) continue;

                // Barge-in: caller interrupted Sofia -> clear Twilio audio buffer immediately
                if ((bool?)serverContent["interrupted"] == true && !string.IsNullOrEmpty(_streamSid))
                {
                    var clearMsg = new JObject
                    {
                        ["event"] = "clear",
                        ["streamSid"] = _streamSid
                    };
                    await GeminiLiveHelper.SendJsonAsync(_twilioWs, clearMsg, cts.Token).ConfigureAwait(false);
                }

                // Capture live transcripts
                var inputTr = serverContent["inputTranscription"] as JObject;
                var inputText = inputTr != null ? (string)inputTr["text"] : null;
                if (!string.IsNullOrWhiteSpace(inputText))
                {
                    AppendTranscript("client", inputText.Trim());
                }

                var outputTr = serverContent["outputTranscription"] as JObject;
                var outputText = outputTr != null ? (string)outputTr["text"] : null;
                if (!string.IsNullOrWhiteSpace(outputText))
                {
                    AppendTranscript("ai", outputText.Trim());
                }

                // Stream Gemini 24kHz PCM16 audio -> 8kHz G.711 mu-law back to Twilio
                var modelTurn = serverContent["modelTurn"] as JObject;
                var parts = modelTurn != null ? modelTurn["parts"] as JArray : null;
                if (parts != null && !string.IsNullOrEmpty(_streamSid))
                {
                    foreach (var part in parts)
                    {
                        var inlineData = part["inlineData"] as JObject;
                        var b64 = inlineData != null ? (string)inlineData["data"] : null;
                        if (string.IsNullOrEmpty(b64)) continue;

                        var pcm24k = Convert.FromBase64String(b64);
                        var mulaw8k = Pcm24kToMuLaw8k(pcm24k);

                        var mediaOut = new JObject
                        {
                            ["event"] = "media",
                            ["streamSid"] = _streamSid,
                            ["media"] = new JObject
                            {
                                ["payload"] = Convert.ToBase64String(mulaw8k)
                            }
                        };
                        await GeminiLiveHelper.SendJsonAsync(_twilioWs, mediaOut, cts.Token).ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task HandleToolCallsAsync(ClientWebSocket geminiWs, JObject toolCall, CancellationToken ct)
        {
            var calls = toolCall["functionCalls"] as JArray;
            if (calls == null || calls.Count == 0) return;

            var responses = new JArray();
            foreach (var fn in calls)
            {
                var id = (string)fn["id"];
                var name = (string)fn["name"];
                var args = fn["args"] as JObject ?? new JObject();
                var resultObj = new JObject();

                if (name == "create_booking")
                {
                    _callerName = (string)args["caller_name"] ?? _callerName ?? "Client";
                    _serviceName = (string)args["service"] ?? _serviceName ?? "Service visit";
                    var startsAt = (string)args["starts_at"];
                    if (string.IsNullOrWhiteSpace(startsAt))
                    {
                        resultObj["ok"] = false;
                        resultObj["message"] = "The caller's preferred appointment date and time are still required. Ask for them before confirming a booking.";
                        responses.Add(new JObject
                        {
                            ["id"] = id,
                            ["name"] = name,
                            ["response"] = resultObj
                        });
                        continue;
                    }
                    var address = (string)args["address"] ?? "";
                    var notes = (string)args["notes"] ?? "";

                    var booking = ReceptionistStore.Instance.SaveBooking(_tenantId, new ReceptionistBookingDto
                    {
                        CallerName = _callerName,
                        CallerPhone = _callerPhone ?? "",
                        StartsAt = startsAt,
                        Mode = "ai_phone",
                        Status = "pending_confirmation",
                        Notes = string.IsNullOrWhiteSpace(address) ? (_serviceName + " " + notes).Trim() : (_serviceName + " • " + address + " " + notes).Trim()
                    });

                    _callStatus = "answered";
                    _calendarNote = "Appointment request pending owner confirmation: " + startsAt + (string.IsNullOrWhiteSpace(address) ? "" : " • " + address);
                    resultObj["ok"] = true;
                    resultObj["booking_id"] = booking.Id;
                    resultObj["message"] = "Appointment request saved but is not confirmed until the owner confirms the time; calendar integration is not connected.";

                    TrySendSmsConfirmation(_callerPhone, "ServiceApp: We received your appointment request for " + _callerName + " (" + _serviceName + ") at " + startsAt + ". The business will confirm the appointment separately.");
                }
                else if (name == "request_callback")
                {
                    _callerName = (string)args["caller_name"] ?? _callerName ?? "Client";
                    _serviceName = (string)args["service"] ?? _serviceName ?? "Callback";
                    var notes = (string)args["notes"] ?? "";
                    _callStatus = "callback";
                    _calendarNote = "Callback requested: " + notes;
                    var tenantForCallback = ReceptionistStore.Instance.GetTenant(_tenantId);
                    var ownerPhone = tenantForCallback?.Config?.TransferNumber;
                    var callbackSent = TrySendSms(ownerPhone, "ServiceApp callback requested. Caller: " + _callerName + ". Number: " + (_callerPhone ?? "not provided") + ". Service: " + _serviceName + ". Notes: " + notes);
                    resultObj["ok"] = true;
                    resultObj["message"] = callbackSent ? "Callback request saved and owner notification SMS accepted by Twilio." : "Callback request saved, but owner SMS notification could not be sent. Do not claim the owner has been notified.";
                }
                else if (name == "transfer_to_owner")
                {
                    var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                    var transferNum = tenant != null && tenant.Config != null ? tenant.Config.TransferNumber : null;
                    if (!string.IsNullOrWhiteSpace(transferNum) && !string.IsNullOrWhiteSpace(_callSid))
                    {
                        try
                        {
                            var creds = GetTwilioCredentials();
                            if (string.IsNullOrWhiteSpace(creds.AccountSid) || string.IsNullOrWhiteSpace(creds.AuthToken)) throw new InvalidOperationException("Twilio credentials are not configured.");
                            TwilioClient.Init(creds.AccountSid, creds.AuthToken);
                            var safeNumber = System.Security.SecurityElement.Escape(transferNum.Trim());
                            var twiml = new Twilio.Types.Twiml("<Response><Dial answerOnBridge=\"true\" timeout=\"25\"><Number>" + safeNumber + "</Number></Dial></Response>");
                            var updatedCall = Twilio.Rest.Api.V2010.Account.CallResource.Update(pathSid: _callSid, twiml: twiml);
                            resultObj["ok"] = updatedCall != null;
                            resultObj["message"] = updatedCall != null ? "The call transfer has been initiated." : "The call transfer could not be started; offer a callback.";
                        }
                        catch (Exception ex)
                        {
                            Log.Warn(ex, "GeminiTwilioBridge: Owner call transfer failed.");
                            resultObj["ok"] = false;
                            resultObj["message"] = "The call transfer failed. Offer to record a callback instead.";
                        }
                    }
                    else
                    {
                        resultObj["ok"] = false;
                        resultObj["message"] = "Owner transfer number or active call identifier is missing; offer a callback instead.";
                    }
                }

                responses.Add(new JObject
                {
                    ["id"] = id,
                    ["name"] = name,
                    ["response"] = resultObj
                });
            }

            var toolResponseMsg = new JObject
            {
                ["toolResponse"] = new JObject
                {
                    ["functionResponses"] = responses
                }
            };
            await GeminiLiveHelper.SendJsonAsync(geminiWs, toolResponseMsg, ct).ConfigureAwait(false);
        }

        private void AppendTranscript(string speaker, string text)
        {
            lock (_transcriptLock)
            {
                if (_transcript.Count > 0 && _transcript[_transcript.Count - 1].Speaker == speaker)
                {
                    _transcript[_transcript.Count - 1].Text = (_transcript[_transcript.Count - 1].Text + " " + text).Trim();
                }
                else
                {
                    _transcript.Add(new ReceptionistTranscriptLineDto
                    {
                        Speaker = speaker,
                        Role = speaker == "ai" ? "assistant" : "user",
                        Text = text
                    });
                }
            }
        }

        private void PersistCompletedCall()
        {
            if (string.IsNullOrWhiteSpace(_tenantId)) return;
            var durationSec = Math.Max(1, (int)(DateTime.UtcNow - _startedUtc).TotalSeconds);
            List<ReceptionistTranscriptLineDto> snapshot;
            lock (_transcriptLock) { snapshot = _transcript.ToList(); }

            var summary = string.IsNullOrWhiteSpace(_calendarNote)
                ? ((_callerName ?? "Caller") + " — " + (_serviceName ?? "Phone inquiry"))
                : ((_callerName ?? "Caller") + " — " + (_serviceName ?? "Service") + ". " + _calendarNote);

            var call = new ReceptionistCallDto
            {
                Id = string.IsNullOrWhiteSpace(_callSid) ? Guid.NewGuid().ToString("D") : _callSid,
                Name = string.IsNullOrWhiteSpace(_callerName) ? (_callerPhone ?? "Caller") : _callerName,
                Phone = _callerPhone,
                Service = string.IsNullOrWhiteSpace(_serviceName) ? "Phone inquiry" : _serviceName,
                Time = _startedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                DateLabel = _startedUtc.ToString("dd/MM HH:mm"),
                Status = _callStatus,
                Duration = string.Format("{0:00}:{1:00}", durationSec / 60, durationSec % 60),
                Summary = summary,
                CalendarNote = _calendarNote,
                Transcript = snapshot
            };

            try
            {
                ReceptionistStore.Instance.SaveCall(_tenantId, call, durationSec);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GeminiTwilioBridge: Failed to persist completed call.");
            }
        }

        private static (string AccountSid, string AuthToken) GetTwilioCredentials()
        {
            var sid = Environment.GetEnvironmentVariable("Integrations__Twilio__AccountSid") ?? Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID") ?? System.Configuration.ConfigurationManager.AppSettings["TwilioAccountSid"];
            var token = Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken") ?? Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? System.Configuration.ConfigurationManager.AppSettings["TwilioAuthToken"];
            return (sid, token);
        }

        private bool TrySendSms(string toPhone, string body)
        {
            try
            {
                var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                var fromNumber = ReceptionistStore.DefaultTwilioNumber();
                if (tenant == null || string.IsNullOrWhiteSpace(toPhone) || string.IsNullOrWhiteSpace(fromNumber)) return false;
                var creds = GetTwilioCredentials();
                if (string.IsNullOrWhiteSpace(creds.AccountSid) || string.IsNullOrWhiteSpace(creds.AuthToken) || creds.AuthToken.Contains("__TWILIO_AUTH_TOKEN__")) return false;
                TwilioClient.Init(creds.AccountSid, creds.AuthToken);
                var message = MessageResource.Create(
                    to: new PhoneNumber(toPhone),
                    from: new PhoneNumber(fromNumber),
                    body: body,
                    statusCallback: new Uri("https://api.serviceapp.mobi/api/twilio/status"));
                if (message == null || string.IsNullOrWhiteSpace(message.Sid)) return false;
                try
                {
                    ReceptionistStore.Instance.SaveOutboundMessage(_tenantId, new ReceptionistMessageStatusDto
                    {
                        MessageSid = message.Sid,
                        ToPhone = toPhone,
                        FromPhone = fromNumber,
                        Channel = "sms",
                        Status = message.Status.ToString()
                    });
                }
                catch (Exception persistEx)
                {
                    // The SMS has already been accepted by Twilio; a local audit write failure
                    // must not incorrectly report the outbound send as failed.
                    Log.Warn(persistEx, "GeminiTwilioBridge: SMS accepted by Twilio but message status could not be persisted.");
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "GeminiTwilioBridge: SMS send failed.");
                return false;
            }
        }

        private void TrySendSmsConfirmation(string toPhone, string body)
        {
            var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
            if (tenant == null || tenant.Config == null || !tenant.Config.SmsConfirmation) return;
            if (!TrySendSms(toPhone, body)) Log.Warn("GeminiTwilioBridge: SMS confirmation was not accepted by Twilio.");
        }
        // ---- Pure C# Audio Transcoding (zero native dependencies) ----

        private static byte[] MuLawToPcm16(byte[] mulaw)
        {
            var pcm = new byte[mulaw.Length * 2];
            for (int i = 0; i < mulaw.Length; i++)
            {
                short sample = MuLawDecodeSample(mulaw[i]);
                pcm[i * 2] = (byte)(sample & 0xFF);
                pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            return pcm;
        }

        private static byte[] Pcm24kToMuLaw8k(byte[] pcm24k)
        {
            int totalSamples24k = pcm24k.Length / 2;
            int outSamples8k = totalSamples24k / 3;
            var mulaw = new byte[outSamples8k];
            for (int i = 0; i < outSamples8k; i++)
            {
                int baseIdx = i * 3 * 2;
                int s0 = (short)(pcm24k[baseIdx] | (pcm24k[baseIdx + 1] << 8));
                int s1 = (short)(pcm24k[baseIdx + 2] | (pcm24k[baseIdx + 3] << 8));
                int s2 = (short)(pcm24k[baseIdx + 4] | (pcm24k[baseIdx + 5] << 8));
                short avg = (short)((s0 + s1 + s2) / 3);
                mulaw[i] = MuLawEncodeSample(avg);
            }
            return mulaw;
        }

        private static short MuLawDecodeSample(byte uVal)
        {
            uVal = (byte)~uVal;
            int sign = (uVal & 0x80);
            int exponent = (uVal >> 4) & 0x07;
            int mantissa = uVal & 0x0F;
            int sample = ((mantissa << 3) + 0x84) << exponent;
            sample -= 0x84;
            return (short)(sign != 0 ? -sample : sample);
        }

        private static byte MuLawEncodeSample(short sample)
        {
            const int bias = 0x84;
            const int clip = 32635;
            int sign = (sample >> 8) & 0x80;
            int mag = sign != 0 ? -sample : sample;
            if (mag > clip) mag = clip;
            mag += bias;

            int exponent = 7;
            for (int expMask = 0x4000; (mag & expMask) == 0 && exponent > 0; exponent--, expMask >>= 1) { }
            int mantissa = (mag >> (exponent + 3)) & 0x0F;
            return (byte)~(sign | (exponent << 4) | mantissa);
        }
    }
}
