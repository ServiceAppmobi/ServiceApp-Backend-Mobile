using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace RoyalApps.Areas.api.Receptionist
{
    /// <summary>
    /// Helper for Gemini 4 Live API (v1beta): builds natural receptionist instructions,
    /// creates short-lived ephemeral tokens for iOS/Android live voice tests,
    /// and generates real Gemini voice WAV previews.
    /// </summary>
    public static class GeminiLiveHelper
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        public const string LiveModel = "gemini-4-live";
        public const string LiveWebSocketBaseUrl = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
        public const string EphemeralTokenEndpoint = "https://generativelanguage.googleapis.com/v1beta/auth_tokens";

        static GeminiLiveHelper()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        public static string GetGeminiApiKey()
        {
            var key = System.Configuration.ConfigurationManager.AppSettings["GeminiApiKey"];
            if (string.IsNullOrWhiteSpace(key) || key.Contains("__GEMINI_API_KEY__"))
            {
                key = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            }
            return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
        }

        /// Standard greeting when the owner left the greeting field empty.
        /// Names no company or service, in the selected language.
        public static string StandardGreeting(string language)
        {
            var lang = (language ?? "").Trim().ToLowerInvariant();
            if (lang.StartsWith("pt")) return "Olá, obrigado por ligar. Como posso ajudar?";
            if (lang.StartsWith("es")) return "Hola, gracias por llamar. ¿En qué puedo ayudarle?";
            if (lang.StartsWith("fr")) return "Bonjour, merci de votre appel. Comment puis-je vous aider ?";
            if (lang.StartsWith("pl")) return "Dzień dobry, dziękuję za telefon. W czym mogę pomóc?";
            if (lang.StartsWith("de")) return "Guten Tag, vielen Dank für Ihren Anruf. Wie kann ich Ihnen helfen?";
            if (lang.StartsWith("it")) return "Buongiorno, grazie per aver chiamato. Come posso aiutarla?";
            if (lang.StartsWith("nl")) return "Goedendag, bedankt voor uw telefoontje. Waarmee kan ik u helpen?";
            if (lang.StartsWith("ar")) return "مرحباً، شكراً لاتصالك. كيف يمكنني مساعدتك؟";
            if (lang.StartsWith("bn")) return "নমস্কার, ফোন করার জন্য ধন্যবাদ। আমি কীভাবে আপনাকে সাহায্য করতে পারি?";
            if (lang.StartsWith("hi")) return "नमस्ते, कॉल करने के लिए धन्यवाद। मैं आपकी कैसे मदद कर सकता हूँ?";
            if (lang.StartsWith("ja")) return "お電話ありがとうございます。どのようなご用件でしょうか？";
            if (lang.StartsWith("ko")) return "전화해 주셔서 감사합니다. 무엇을 도와드릴까요?";
            if (lang.StartsWith("ru")) return "Здравствуйте, спасибо за звонок. Чем я могу вам помочь?";
            if (lang.StartsWith("tr")) return "Merhaba, aradığınız için teşekkür ederim. Size nasıl yardımcı olabilirim?";
            if (lang.StartsWith("ur")) return "السلام علیکم، کال کرنے کا شکریہ۔ میں آپ کی کیا مدد کر سکتا ہوں؟";
            if (lang.StartsWith("vi")) return "Xin chào, cảm ơn bạn đã gọi. Tôi có thể giúp gì cho bạn?";
            if (lang.StartsWith("zh")) return "您好，感谢您的来电。请问有什么可以帮您？";
            return "Hello, thank you for calling. How can I help you?";
        }

        /// Owner greeting, or empty when unset / still the old built-in
        /// default that named ServiceApp (treated as not provided).
        public static string EffectiveGreeting(ReceptionistConfigDto cfg)
        {
            var text = cfg == null ? "" : (cfg.GreetingText ?? "").Trim();
            if (text == "Hello, thank you for calling ServiceApp. How can I help you today?"
                || text == "Hello, you've reached ServiceApp. How can I help you and what appointment time works best?"
                || text == "Dzień dobry, dodzwoniłeś się do ServiceApp. W czym mogę pomóc i jaki termin wizyty zapisać?")
            {
                return "";
            }
            return text;
        }

        public static string BuildSystemInstruction(ReceptionistConfigDto cfg)
        {
            if (cfg == null) cfg = ReceptionistConfigDto.CreateDefault();
            var name = string.IsNullOrWhiteSpace(cfg.ReceptionistName) ? "Sofia" : cfg.ReceptionistName.Trim();
            var sb = new StringBuilder();
            sb.AppendLine("You are " + name + ", a warm, natural, human-sounding phone receptionist.");
            sb.AppendLine("VOICE & DELIVERY RULES:");
            sb.AppendLine("- Speak naturally like a real friendly human receptionist, never robotic or overly formal.");
            sb.AppendLine("- Keep every reply concise (1 to 2 short sentences) so the phone conversation flows smoothly.");
            var accepted = (cfg.AcceptedLanguages ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var registeredLocale = string.IsNullOrWhiteSpace(cfg.VoiceLanguage) ? "en-US" : cfg.VoiceLanguage.Trim();
            var registeredLanguage = registeredLocale.Split('-')[0];
            sb.AppendLine("- Your business owner's registered/default language is " + registeredLocale + ". Start in this language unless the caller speaks another language.");
            sb.AppendLine("- Automatically detect the caller's language and respond in that same language whenever it is supported by Gemini Live. Never force the caller to use the owner's language.");
            sb.AppendLine("- The languages enabled for this receptionist are: " + (accepted.Count == 0 ? registeredLanguage : string.Join(", ", accepted)) + ". The owner can change the default voice language in settings.");
            sb.AppendLine("- Supported voice locales include Arabic, Bengali, German, English, Spanish, French, Hindi, Italian, Japanese, Korean, Dutch, Polish, Portuguese, Russian, Turkish, Urdu, Vietnamese and Chinese. If a language is not supported, politely offer the owner's registered language or English.");
            sb.AppendLine("- Use natural conversational phrasing, brief acknowledgements (e.g. 'Claro', 'Of course', 'Oczywiście'), and never read out bullet points or markdown.");
            sb.AppendLine("- If the caller interrupts you, stop immediately and respond to what they just said.");
            sb.AppendLine("- Do not claim that an appointment is booked until the booking tool confirms that it has been saved. Do not claim an SMS or WhatsApp was sent unless the messaging tool confirms success.");
            sb.AppendLine();
            sb.AppendLine("CONVERSATION GOALS:");
            var ownerGreeting = EffectiveGreeting(cfg);
            if (!string.IsNullOrWhiteSpace(ownerGreeting))
            {
                sb.AppendLine("1. Greet the caller with exactly this owner-provided greeting, word for word: \"" + ownerGreeting + "\"");
            }
            else
            {
                sb.AppendLine("1. Greet the caller with a standard greeting in the caller's language, e.g. \"Hello, thank you for calling. How can I help you?\" Do NOT name or invent any company, business or service in the greeting.");
            }
            sb.AppendLine("2. Ask for their name and what service or issue they need help with.");
            if (cfg.BookingEnabled)
            {
                sb.AppendLine("3. Ask whether they want to book an appointment or receive a callback.");
                sb.AppendLine("4. If booking: ask for their preferred date/time and street address, then call the create_booking tool and confirm naturally.");
            }
            else
            {
                sb.AppendLine("3. Let them know you will take a message for a callback, then call the request_callback tool.");
            }
            sb.AppendLine("5. If the caller has an urgent matter or explicitly asks to speak directly with the owner and a transfer number is available, call transfer_to_owner.");
            sb.AppendLine();
            sb.AppendLine("BUSINESS DETAILS:");
            if (!string.IsNullOrWhiteSpace(cfg.OwnerName)) sb.AppendLine("- Owner: " + cfg.OwnerName);
            if (!string.IsNullOrWhiteSpace(cfg.ServicesText)) sb.AppendLine("- Services: " + cfg.ServicesText);
            if (!string.IsNullOrWhiteSpace(cfg.PricingText)) sb.AppendLine("- Pricing: " + cfg.PricingText);
            if (!string.IsNullOrWhiteSpace(cfg.HoursText)) sb.AppendLine("- Working Hours: " + cfg.HoursText);
            if (!string.IsNullOrWhiteSpace(cfg.AcceptedLanguages)) sb.AppendLine("- Accepted Languages: " + cfg.AcceptedLanguages);
            if (cfg.VisitDurationMinutes > 0) sb.AppendLine("- Standard Visit Duration: " + cfg.VisitDurationMinutes + " minutes");
            if (!string.IsNullOrWhiteSpace(cfg.FactsText)) sb.AppendLine("- Additional Notes: " + cfg.FactsText);
            return sb.ToString();
        }

        public static JObject BuildLiveSetupPayload(ReceptionistConfigDto cfg, bool includeTools)
        {
            if (cfg == null) cfg = ReceptionistConfigDto.CreateDefault();
            var voiceName = string.IsNullOrWhiteSpace(cfg.VoiceName)
                ? (System.Configuration.ConfigurationManager.AppSettings["ReceptionistDefaultVoice"] ?? "Aoede")
                : cfg.VoiceName.Trim();

            var speechConfig = new JObject
            {
                ["voiceConfig"] = new JObject
                {
                    ["prebuiltVoiceConfig"] = new JObject
                    {
                        ["voiceName"] = voiceName
                    }
                }
            };
            if (!string.IsNullOrWhiteSpace(cfg.VoiceLanguage))
            {
                speechConfig["languageCode"] = cfg.VoiceLanguage.Trim();
            }

            var setup = new JObject
            {
                ["model"] = "models/" + LiveModel,
                ["generationConfig"] = new JObject
                {
                    ["responseModalities"] = new JArray("AUDIO"),
                    ["speechConfig"] = speechConfig
                },
                ["systemInstruction"] = new JObject
                {
                    ["parts"] = new JArray(new JObject { ["text"] = BuildSystemInstruction(cfg) })
                },
                ["inputAudioTranscription"] = new JObject(),
                ["outputAudioTranscription"] = new JObject()
            };

            if (includeTools)
            {
                setup["tools"] = new JArray(new JObject
                {
                    ["functionDeclarations"] = new JArray(
                        new JObject
                        {
                            ["name"] = "create_booking",
                            ["description"] = "Books a service appointment once the caller has given their name, service needed, preferred date/time, and address.",
                            ["parameters"] = new JObject
                            {
                                ["type"] = "OBJECT",
                                ["properties"] = new JObject
                                {
                                    ["caller_name"] = new JObject { ["type"] = "STRING", ["description"] = "Caller full name" },
                                    ["service"] = new JObject { ["type"] = "STRING", ["description"] = "Requested service or problem description" },
                                    ["starts_at"] = new JObject { ["type"] = "STRING", ["description"] = "Requested date and time in ISO-8601 or clear readable form" },
                                    ["address"] = new JObject { ["type"] = "STRING", ["description"] = "Street address for the visit" },
                                    ["notes"] = new JObject { ["type"] = "STRING", ["description"] = "Extra notes" }
                                },
                                ["required"] = new JArray("caller_name", "service", "starts_at")
                            }
                        },
                        new JObject
                        {
                            ["name"] = "request_callback",
                            ["description"] = "Records a callback request when the caller prefers the specialist to call them back.",
                            ["parameters"] = new JObject
                            {
                                ["type"] = "OBJECT",
                                ["properties"] = new JObject
                                {
                                    ["caller_name"] = new JObject { ["type"] = "STRING" },
                                    ["service"] = new JObject { ["type"] = "STRING" },
                                    ["notes"] = new JObject { ["type"] = "STRING" }
                                },
                                ["required"] = new JArray("caller_name", "service")
                            }
                        },
                        new JObject
                        {
                            ["name"] = "transfer_to_owner",
                            ["description"] = "Transfers an urgent call directly to the business owner.",
                            ["parameters"] = new JObject
                            {
                                ["type"] = "OBJECT",
                                ["properties"] = new JObject
                                {
                                    ["reason"] = new JObject { ["type"] = "STRING" }
                                }
                            }
                        }
                    )
                });
            }

            return new JObject { ["setup"] = setup };
        }

        /// <summary>
        /// Issues a short-lived Gemini Live Ephemeral Token (POST /v1beta/auth_tokens)
        /// so iOS and Android clients can run a direct Live Voice Test without exposing GEMINI_API_KEY.
        /// </summary>
        public static async Task<ReceptionistLiveTokenResponse> CreateEphemeralTokenAsync(ReceptionistConfigDto cfg)
        {
            var apiKey = GetGeminiApiKey();
            if (string.IsNullOrEmpty(apiKey))
                throw new InvalidOperationException("GeminiApiKey is not configured on the backend.");

            if (cfg == null) cfg = ReceptionistConfigDto.CreateDefault();
            var expireUtc = DateTime.UtcNow.AddMinutes(15);
            var newSessionExpireUtc = DateTime.UtcNow.AddMinutes(2);

            var payload = new JObject
            {
                ["uses"] = 1,
                ["expireTime"] = expireUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["newSessionExpireTime"] = newSessionExpireUtc.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };

            var req = new HttpRequestMessage(HttpMethod.Post, EphemeralTokenEndpoint + "?key=" + Uri.EscapeDataString(apiKey));
            req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
            var resp = await Http.SendAsync(req).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                Log.Error("Gemini ephemeral token creation failed ({0}): {1}", (int)resp.StatusCode, body);
                throw new InvalidOperationException("Gemini ephemeral token request failed: " + (int)resp.StatusCode);
            }

            var json = JObject.Parse(body);
            var tokenName = (string)json["name"] ?? (string)json["token"];
            var voiceName = string.IsNullOrWhiteSpace(cfg.VoiceName) ? "Aoede" : cfg.VoiceName.Trim();
            var voiceLang = string.IsNullOrWhiteSpace(cfg.VoiceLanguage) ? "pt-BR" : cfg.VoiceLanguage.Trim();

            return new ReceptionistLiveTokenResponse
            {
                Token = tokenName,
                Model = "models/" + LiveModel,
                VoiceName = voiceName,
                VoiceLanguage = voiceLang,
                WebSocketUrl = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContentConstrained?access_token=" + Uri.EscapeDataString(tokenName ?? ""),
                SystemInstruction = BuildSystemInstruction(cfg),
                ExpiresAt = expireUtc.ToString("yyyy-MM-ddTHH:mm:ssZ")
            };
        }

        /// <summary>
        /// Generates a short, natural human-sounding WAV (24kHz PCM16) preview using Gemini 4 Live
        /// so iOS and Android users can hear the real Gemini voice instead of robotic AVSpeechSynthesizer.
        /// </summary>
        public static async Task<byte[]> SynthesizePreviewWavAsync(string voiceName, string languageCode, string textToSpeak)
        {
            var apiKey = GetGeminiApiKey();
            if (string.IsNullOrEmpty(apiKey))
                throw new InvalidOperationException("GeminiApiKey is not configured on the backend.");

            var cfg = ReceptionistConfigDto.CreateDefault();
            cfg.VoiceName = string.IsNullOrWhiteSpace(voiceName) ? "Aoede" : voiceName.Trim();
            cfg.VoiceLanguage = string.IsNullOrWhiteSpace(languageCode) ? "pt-BR" : languageCode.Trim();
            var promptText = string.IsNullOrWhiteSpace(textToSpeak) ? StandardGreeting(cfg.VoiceLanguage) : textToSpeak.Trim();

            using (var ws = new ClientWebSocket())
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var uri = new Uri(LiveWebSocketBaseUrl + "?key=" + Uri.EscapeDataString(apiKey));
                await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);

                var setup = BuildLiveSetupPayload(cfg, false);
                setup["setup"]["systemInstruction"]["parts"][0]["text"] =
                    "You are a warm, natural human receptionist. Speak ONLY the exact greeting line the user gives you, with natural human warmth and pacing. Do not add any extra commentary.";
                await SendJsonAsync(ws, setup, cts.Token).ConfigureAwait(false);

                var pcmOut = new MemoryStream();
                var sentPrompt = false;
                var buffer = new byte[32768];

                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    var msg = await ReceiveTextMessageAsync(ws, buffer, cts.Token).ConfigureAwait(false);
                    if (msg == null) break;

                    var json = JObject.Parse(msg);
                    if (!sentPrompt && json["setupComplete"] != null)
                    {
                        sentPrompt = true;
                        var userMsg = new JObject
                        {
                            ["realtimeInput"] = new JObject
                            {
                                ["text"] = "Please say this greeting warmly and naturally: " + promptText
                            }
                        };
                        await SendJsonAsync(ws, userMsg, cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    var serverContent = json["serverContent"] as JObject;
                    if (serverContent != null)
                    {
                        var modelTurn = serverContent["modelTurn"] as JObject;
                        var parts = modelTurn != null ? modelTurn["parts"] as JArray : null;
                        if (parts != null)
                        {
                            foreach (var part in parts)
                            {
                                var inlineData = part["inlineData"] as JObject;
                                var b64 = inlineData != null ? (string)inlineData["data"] : null;
                                if (!string.IsNullOrEmpty(b64))
                                {
                                    var chunk = Convert.FromBase64String(b64);
                                    pcmOut.Write(chunk, 0, chunk.Length);
                                }
                            }
                        }
                        if ((bool?)serverContent["turnComplete"] == true && pcmOut.Length > 0)
                        {
                            break;
                        }
                    }
                }

                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None).ConfigureAwait(false);
                }
                catch { }

                return WrapPcm16AsWav(pcmOut.ToArray(), 24000, 1, 16);
            }
        }

        public static async Task SendJsonAsync(WebSocket ws, JObject payload, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }

        public static async Task<string> ReceiveTextMessageAsync(WebSocket ws, byte[] buffer, CancellationToken ct)
        {
            using (var ms = new MemoryStream())
            {
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static byte[] WrapPcm16AsWav(byte[] pcmData, int sampleRate, short channels, short bitsPerSample)
        {
            using (var ms = new MemoryStream(44 + pcmData.Length))
            using (var bw = new BinaryWriter(ms))
            {
                int byteRate = sampleRate * channels * (bitsPerSample / 8);
                short blockAlign = (short)(channels * (bitsPerSample / 8));
                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + pcmData.Length);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1); // PCM
                bw.Write(channels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write(blockAlign);
                bw.Write(bitsPerSample);
                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(pcmData.Length);
                bw.Write(pcmData);
                return ms.ToArray();
            }
        }
    }
}
