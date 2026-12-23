using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NLog;
using System.IO;
using System.Text;
using RoyalApps.Infrastructure.SharePoint;
using RoyalApps.Repositories;
using Twilio;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace RoyalApps.Areas.api.Receptionist
{
    /// <summary>
    /// Real-time bidirectional audio bridge between Twilio Media Streams (G.711 mu-law 8kHz)
    /// and Gemini 4 Live API (PCM16 8kHz input / PCM16 24kHz output -> downsampled to mu-law 8kHz).
    /// Runs directly inside the existing ASP.NET IIS Elastic Beanstalk host with zero extra instances.
    /// </summary>
    public sealed class GeminiTwilioBridge
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        private readonly WebSocket _twilioWs;
        private readonly IContactDocumentService _contactDocuments;
        private readonly IUserDetailsRepository _userDetails;
        private readonly List<ReceptionistTranscriptLineDto> _transcript = new List<ReceptionistTranscriptLineDto>();
        private readonly object _transcriptLock = new object();

        private string _streamSid;
        private string _callSid;
        private string _tenantId;
        private string _tenantOwnerUserId;
        private string _callerPhone;
        private string _callerName;
        private string _serviceName;
        private string _calendarNote;
        private string _callStatus = "answered";
        private DateTime _startedUtc = DateTime.UtcNow;

        public GeminiTwilioBridge(WebSocket twilioWs, IContactDocumentService contactDocuments = null, IUserDetailsRepository userDetails = null)
        {
            _twilioWs = twilioWs;
            _contactDocuments = contactDocuments;
            _userDetails = userDetails;
        }

        public async Task RunAsync()
        {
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

            await PersistCompletedCallAsync().ConfigureAwait(false);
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

                    var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                    _tenantOwnerUserId = tenant != null ? tenant.OwnerUserId : null;
                    var cfg = tenant != null ? tenant.Config : ReceptionistConfigDto.CreateDefault();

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
                        Status = "confirmed",
                        Notes = string.IsNullOrWhiteSpace(address) ? (_serviceName + " " + notes).Trim() : (_serviceName + " • " + address + " " + notes).Trim()
                    });

                    _callStatus = "answered";
                    _calendarNote = "Booked: " + startsAt + (string.IsNullOrWhiteSpace(address) ? "" : " • " + address);
                    resultObj["ok"] = true;
                    resultObj["booking_id"] = booking.Id;
                    resultObj["message"] = "Appointment saved successfully.";

                    TrySendSmsConfirmation(_callerPhone, "ServiceApp: Appointment confirmed for " + _callerName + " (" + _serviceName + ") at " + startsAt + ".");
                }
                else if (name == "request_callback")
                {
                    _callerName = (string)args["caller_name"] ?? _callerName ?? "Client";
                    _serviceName = (string)args["service"] ?? _serviceName ?? "Callback";
                    var notes = (string)args["notes"] ?? "";
                    _callStatus = "callback";
                    _calendarNote = "Callback requested: " + notes;
                    resultObj["ok"] = true;
                    resultObj["message"] = "Callback request recorded.";
                }
                else if (name == "transfer_to_owner")
                {
                    var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                    var transferNum = tenant != null && tenant.Config != null ? tenant.Config.TransferNumber : null;
                    if (!string.IsNullOrWhiteSpace(transferNum))
                    {
                        resultObj["ok"] = true;
                        resultObj["message"] = "Owner transfer requested to " + transferNum + ".";
                    }
                    else
                    {
                        resultObj["ok"] = false;
                        resultObj["message"] = "Owner transfer number is not configured; offer a callback instead.";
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

        private async Task PersistCompletedCallAsync()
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
                await ArchiveTranscriptToSharePointAsync(call).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "GeminiTwilioBridge: Failed to persist completed call.");
            }
        }


        private async Task ArchiveTranscriptToSharePointAsync(ReceptionistCallDto call)
        {
            if (_contactDocuments == null || _userDetails == null || call == null || call.Transcript == null || call.Transcript.Count == 0)
                return;

            try
            {
                AspNetUserDetails details = null;
                if (!string.IsNullOrWhiteSpace(_tenantOwnerUserId))
                {
                    details = _userDetails.GetByUserId(_tenantOwnerUserId)
                        ?? _userDetails.GetByLoginOrEmail(_tenantOwnerUserId, null);
                    if (details == null && _tenantOwnerUserId.Contains("@", StringComparison.Ordinal))
                        details = _userDetails.GetByLoginOrEmail(_tenantOwnerUserId, _tenantOwnerUserId);
                }

                if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
                {
                    Log.Warn("GeminiTwilioBridge: transcript saved in receptionist store but SharePoint contact could not be resolved for tenant {0}.", _tenantId);
                    return;
                }

                var text = new StringBuilder();
                text.AppendLine("ServiceApp AI Receptionist — call transcript");
                text.AppendLine("Call ID: " + (call.Id ?? string.Empty));
                text.AppendLine("Started: " + (call.Time ?? string.Empty));
                text.AppendLine("Caller: " + (call.Name ?? string.Empty));
                text.AppendLine("Phone: " + (call.Phone ?? string.Empty));
                text.AppendLine("Summary: " + (call.Summary ?? string.Empty));
                text.AppendLine();
                foreach (var line in call.Transcript)
                {
                    var speaker = string.IsNullOrWhiteSpace(line.Role) ? (line.Speaker ?? "unknown") : line.Role;
                    text.AppendLine(speaker + ": " + (line.Text ?? string.Empty));
                }

                var safeId = new string((call.Id ?? Guid.NewGuid().ToString("N"))
                    .Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').Take(80).ToArray());
                if (string.IsNullOrWhiteSpace(safeId)) safeId = Guid.NewGuid().ToString("N");
                var bytes = Encoding.UTF8.GetBytes(text.ToString());
                using (var stream = new MemoryStream(bytes, writable: false))
                {
                    await _contactDocuments.UploadAsync(
                        contactId,
                        ContactDocumentCategory.AiReceptionist,
                        "call-" + safeId + "-transcript.txt",
                        "text/plain",
                        stream,
                        bytes.Length,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // A failed SharePoint archive must not interrupt call completion or billing.
                Log.Error(ex, "GeminiTwilioBridge: failed to archive call transcript to the AI Receptionist SharePoint category.");
            }
        }

        private void TrySendSmsConfirmation(string toPhone, string body)
        {
            try
            {
                var tenant = ReceptionistStore.Instance.GetTenant(_tenantId);
                if (tenant == null || tenant.Config == null || !tenant.Config.SmsConfirmation) return;
                if (string.IsNullOrWhiteSpace(toPhone)) return;

                var sid = Environment.GetEnvironmentVariable("Integrations__Twilio__AccountSid");
                if (string.IsNullOrWhiteSpace(sid)) sid = Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID");
                if (string.IsNullOrWhiteSpace(sid)) sid = System.Configuration.ConfigurationManager.AppSettings["TwilioAccountSid"];

                var token = Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken");
                if (string.IsNullOrWhiteSpace(token)) token = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN");
                if (string.IsNullOrWhiteSpace(token)) token = System.Configuration.ConfigurationManager.AppSettings["TwilioAuthToken"];

                var from = tenant.TwilioNumber ?? ReceptionistStore.DefaultTwilioNumber();
                if (string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(token) || token.Contains("__TWILIO_AUTH_TOKEN__")) return;

                TwilioClient.Init(sid, token);
                MessageResource.Create(
                    to: new PhoneNumber(toPhone),
                    from: new PhoneNumber(from),
                    body: body
                );
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "GeminiTwilioBridge: SMS confirmation failed.");
            }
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
