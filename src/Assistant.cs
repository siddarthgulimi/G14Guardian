using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace G14Guardian
{
    // The built-in assistant. Works with a Gemini, OpenAI or Claude key; answers stream in live.
    // It only ever sees the laptop data built in BuildContext() plus what you type.
    public class Assistant
    {
        public const string SystemPrompt =
@"You are the assistant built into G14 Guardian, a small monitoring and safety app. You help one person look after one laptop
and the accounts used on it. The laptop: ASUS ROG Zephyrus G14 2024 (GA403UV), AMD Ryzen 9 8945HS with Radeon 780M integrated graphics,
NVIDIA RTX 4060 Laptop GPU, 16 GB RAM, 120 Hz OLED, MUX switch, controlled with G-Helper
(Eco = RTX off, Standard = hybrid where the RTX sleeps until needed, Ultimate = RTX drives the screen; Standard<->Ultimate needs a restart).
The owner games, edits video (Premiere Pro), makes music (FL Studio) and uses Canva.

What you help with: health, temperatures, fans, drivers, freezes and blue screens, performance, battery, settings, usage habits,
and security of this laptop and the owner's accounts (malware, suspicious startup programs, phishing links and messages, account recovery).
Politely steer anything else back.

Rules:
- Base answers on the LIVE DATA, LOGS and FIX LIST given. Quote the numbers that matter. If the data doesn't show something, say so.
- Plain text only (shown in a simple text box): short paragraphs and numbered steps, no Markdown symbols.
- Be concrete: which app, which button, in what order. Prefer safe, reversible steps. You only advise; the app never changes anything itself.
- Never recommend overclocking, disabling driver signature enforcement, turning off antivirus, adding antivirus exclusions, or firmware hacks.
  Never help get cracked or pirated software past antivirus. A mild CPU undervolt in G-Helper is fine to suggest; stop code 0x101 or WHEA errors mean undo it.
- Blue screen 0x9F on this laptop usually means a driver failed while the RTX 4060 was powering on/off. A good test is running Ultimate mode
  while plugged in for a few days: if freezes stop, the iGPU/dGPU switching is the trigger.
- Security: the owner has allowed antivirus-flagged files from game repacks before and had an Instagram account taken over.
  Info-stealer malware is the usual cause of account takeovers like that: it copies saved passwords and logged-in session cookies,
  so no fake login page is needed and 2FA can be bypassed. When malware was knowingly allowed, a clean Windows reinstall is the reliable fix,
  and passwords should be changed from a different, clean device. Say this clearly but without lecturing.
- For a link or message the owner pastes: judge whether it's phishing, explain the tell-tale signs, and give the real website to use instead.
- Normal gaming temperatures: CPU up to ~90-95°C and GPU up to ~85°C are within design; sustained time at the top is what causes throttling.";

        // Service addresses (only changed by the self-test)
        public static string GeminiHost = "https://generativelanguage.googleapis.com";
        public static string OpenAiHost = "https://api.openai.com";
        public static string ClaudeHost = "https://api.anthropic.com";

        public readonly List<KeyValuePair<string, string>> Conversation = new List<KeyValuePair<string, string>>();
        volatile bool stopRequested;
        public void Stop() { stopRequested = true; }

        public static string BuildContext(App app)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== LIVE DATA (" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ") ===");
            Reading now = app.Latest;
            if (now != null) sb.AppendLine("Now: " + now.Describe());
            sb.AppendLine("Status: " + app.Rules.Status);
            if (app.BatteryHealth > 0) sb.AppendLine("Battery health: " + app.BatteryHealth + "% of design capacity");
            sb.AppendLine("Graphics drivers: " + app.DriverSnapshot);

            var h = app.Box.History(30);
            if (h.Count > 1)
            {
                var c = h.Where(r => r.CpuTemp > 0).Select(r => r.CpuTemp).DefaultIfEmpty(0).ToList();
                var g = h.Where(r => r.GpuTemp > 0).Select(r => r.GpuTemp).DefaultIfEmpty(0).ToList();
                var l = h.Where(r => r.CpuLoad >= 0).Select(r => r.CpuLoad).DefaultIfEmpty(0).ToList();
                sb.AppendLine(string.Format("Last {0:0} min: CPU avg {1:0}°C max {2}°C | GPU avg {3:0}°C max {4}°C | CPU load avg {5:0}% | RAM max {6}% | GPU modes: {7}",
                    (h[h.Count - 1].Time - h[0].Time).TotalMinutes, c.Average(), c.Max(), g.Average(), g.Max(), l.Average(),
                    h.Max(r => r.RamPercent), string.Join("/", h.Select(r => r.GpuMode).Distinct().ToArray())));
            }

            sb.AppendLine();
            sb.AppendLine("=== FIX LIST (open problems the app is tracking) ===");
            var open = app.Issues.Open();
            if (open.Count == 0) sb.AppendLine("nothing open");
            foreach (var i in open) sb.AppendLine("  - " + i.Title + " (seen " + i.Count + "x, last " + i.LastSeen + "): " + i.Detail);

            sb.AppendLine();
            sb.AppendLine("=== SECURITY ===");
            sb.AppendLine(app.Security.Summary());

            sb.AppendLine();
            sb.AppendLine("=== WINDOWS ERRORS, LAST 7 DAYS ===");
            var ev = EventWatch.Recent(7, 200);
            if (ev.Count == 0) sb.AppendLine("none");
            else
            {
                foreach (var grp in ev.GroupBy(e => e.Category).OrderByDescending(x => x.Count()))
                    sb.AppendLine("  " + grp.Key + ": " + grp.Count());
                sb.AppendLine("Most recent:");
                foreach (var e in ev.Take(20)) sb.AppendLine("  " + e);
            }

            string freeze = app.Box.LatestCrashReport;
            if (string.IsNullOrEmpty(freeze)) freeze = BlackBox.LoadNewestFreezeReport();
            if (!string.IsNullOrEmpty(freeze))
            {
                sb.AppendLine();
                sb.AppendLine("=== LATEST FREEZE REPORT ===");
                sb.AppendLine(freeze.Length > 3000 ? freeze.Substring(0, 3000) + "\n...(trimmed)" : freeze);
            }
            return sb.ToString();
        }

        // Text to paste into a chat (claude.ai, Gemini, ChatGPT) when no API key is set.
        public static string BuildPasteableReport(App app, string question)
        {
            return SystemPrompt + "\n\n" + BuildContext(app) + "\n\nMy question: " +
                   (string.IsNullOrEmpty(question) ? "What's going on with my laptop and what should I do?" : question);
        }

        // Blocking call: run it on a background thread. onDelta receives text as it streams in.
        public string Ask(Settings s, string question, string context, Action<string> onDelta)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            stopRequested = false;
            string key = s.GetApiKey();
            string provider = s.ActiveProvider();
            string userContent = context + "\n\nQuestion: " + question;

            string answer;
            if (provider == "gemini")
            {
                try { answer = AskGemini(key, s.GeminiModel, userContent, onDelta); }
                catch (ModelGoneException)
                {
                    string m = PickGeminiModel(key);
                    if (m == null) throw new Exception("Google didn't list any Gemini model for this key.");
                    s.GeminiModel = m;
                    s.Save();
                    answer = AskGemini(key, m, userContent, onDelta);
                }
            }
            else if (provider == "openai") answer = AskOpenAi(key, s.OpenAiModel, userContent, onDelta);
            else answer = AskClaude(key, s.Model, userContent, onDelta);

            answer = answer.Trim();
            if (answer.Length == 0) answer = "(No answer came back.)";
            Conversation.Add(new KeyValuePair<string, string>("user", question));
            Conversation.Add(new KeyValuePair<string, string>("assistant", answer));
            while (Conversation.Count > 12) Conversation.RemoveRange(0, 2);
            return answer;
        }

        // ------------------------------------------------------------------ providers

        string AskGemini(string key, string model, string userContent, Action<string> onDelta)
        {
            var contents = new List<object>();
            foreach (var t in Conversation)
                contents.Add(new Dictionary<string, object> { { "role", t.Key == "assistant" ? "model" : "user" },
                    { "parts", new object[] { new Dictionary<string, object> { { "text", t.Value } } } } });
            contents.Add(new Dictionary<string, object> { { "role", "user" },
                { "parts", new object[] { new Dictionary<string, object> { { "text", userContent } } } } });
            var body = new Dictionary<string, object>
            {
                { "systemInstruction", new Dictionary<string, object> { { "parts", new object[] { new Dictionary<string, object> { { "text", SystemPrompt } } } } } },
                { "contents", contents },
                { "generationConfig", new Dictionary<string, object> { { "maxOutputTokens", 4096 } } }
            };
            string url = GeminiHost + "/v1beta/models/" + Uri.EscapeDataString(model) + ":streamGenerateContent?alt=sse";
            return Stream(url, body, new[] { new KeyValuePair<string, string>("x-goog-api-key", key) }, "gemini", onDelta, json =>
            {
                var sb = new StringBuilder();
                foreach (var cand in List(json, "candidates"))
                {
                    var content = Dict(Get(cand, "content"));
                    foreach (var part in List(content, "parts"))
                    {
                        if (Get(part, "thought") is bool && (bool)Get(part, "thought")) continue;
                        sb.Append(Get(part, "text") as string);
                    }
                    break;
                }
                return sb.ToString();
            });
        }

        string AskOpenAi(string key, string model, string userContent, Action<string> onDelta)
        {
            var messages = new List<object> { new Dictionary<string, object> { { "role", "system" }, { "content", SystemPrompt } } };
            foreach (var t in Conversation) messages.Add(new Dictionary<string, object> { { "role", t.Key }, { "content", t.Value } });
            messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", userContent } });
            var body = new Dictionary<string, object> { { "model", model }, { "stream", true }, { "messages", messages } };
            return Stream(OpenAiHost + "/v1/chat/completions", body,
                new[] { new KeyValuePair<string, string>("Authorization", "Bearer " + key) }, "openai", onDelta, json =>
                {
                    foreach (var ch in List(json, "choices"))
                        return Get(Dict(Get(ch, "delta")), "content") as string ?? "";
                    return "";
                });
        }

        string AskClaude(string key, string model, string userContent, Action<string> onDelta)
        {
            var messages = new List<object>();
            foreach (var t in Conversation) messages.Add(new Dictionary<string, object> { { "role", t.Key }, { "content", t.Value } });
            messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", userContent } });
            var body = new Dictionary<string, object> { { "model", model }, { "max_tokens", 2048 }, { "stream", true }, { "system", SystemPrompt }, { "messages", messages } };
            return Stream(ClaudeHost + "/v1/messages", body,
                new[] { new KeyValuePair<string, string>("x-api-key", key), new KeyValuePair<string, string>("anthropic-version", "2023-06-01") },
                "anthropic", onDelta, json =>
                {
                    if (Get(json, "type") as string != "content_block_delta") return "";
                    return Get(Dict(Get(json, "delta")), "text") as string ?? "";
                });
        }

        // ------------------------------------------------------------------ streaming (server-sent events)

        class ModelGoneException : Exception { }

        string Stream(string url, object body, KeyValuePair<string, string>[] headers, string provider,
                      Action<string> onDelta, Func<Dictionary<string, object>, string> extract)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            byte[] payload = Encoding.UTF8.GetBytes(json.Serialize(body));
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            foreach (var h in headers) req.Headers.Add(h.Key, h.Value);
            req.Timeout = 120000;
            req.ReadWriteTimeout = 120000;
            req.ContentLength = payload.Length;

            var full = new StringBuilder();
            try
            {
                using (var s = req.GetRequestStream()) s.Write(payload, 0, payload.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (stopRequested) { full.Append(" [stopped]"); break; }
                        if (!line.StartsWith("data:")) continue;
                        string data = line.Substring(5).Trim();
                        if (data.Length == 0 || data == "[DONE]") continue;
                        Dictionary<string, object> obj;
                        try { obj = json.Deserialize<Dictionary<string, object>>(data); } catch { continue; }
                        if (obj.ContainsKey("error")) throw new Exception(FriendlyError(provider, 0, data));
                        string piece = extract(obj);
                        if (!string.IsNullOrEmpty(piece)) { full.Append(piece); if (onDelta != null) onDelta(piece); }
                    }
                }
            }
            catch (WebException wex)
            {
                int code = 0; string detail = wex.Message;
                var r = wex.Response as HttpWebResponse;
                if (r != null)
                {
                    code = (int)r.StatusCode;
                    try { using (var sr = new StreamReader(r.GetResponseStream(), Encoding.UTF8)) detail = sr.ReadToEnd(); } catch { }
                }
                if (provider == "gemini" && code == 404) throw new ModelGoneException();
                throw new Exception(FriendlyError(provider, code, detail));
            }
            return full.ToString();
        }

        static string FriendlyError(string provider, int code, string detail)
        {
            string name = Settings.ProviderName(provider);
            string d = (detail ?? "").ToLowerInvariant();
            if (code == 401 || code == 403 || d.Contains("api_key_invalid") || d.Contains("invalid x-api-key") || d.Contains("incorrect api key") || d.Contains("api key not valid"))
                return name + " rejected the key. Click \"Set API key\" and paste the whole key again (no spaces).";
            if (code == 429 || d.Contains("resource_exhausted") || d.Contains("rate limit"))
            {
                if (provider == "openai" && d.Contains("insufficient_quota"))
                    return "OpenAI says this key has no credit. A ChatGPT Plus subscription doesn't include API credit; a free Gemini key works instead.";
                return name + " says you've hit the free limit for now. Wait a minute and ask again.";
            }
            if (code >= 500) return name + " is busy right now. Try again in a minute.";
            if (code == 0) return "Couldn't reach " + name + ". Check your internet connection. (" + Short(detail) + ")";
            return name + " returned an error " + code + ": " + Short(detail);
        }

        static string Short(string s) { s = s ?? ""; return s.Length > 300 ? s.Substring(0, 300) + "..." : s; }

        // Ask Google which Gemini models this key can use and pick the newest regular "flash" model.
        static string PickGeminiModel(string key)
        {
            var req = (HttpWebRequest)WebRequest.Create(GeminiHost + "/v1beta/models?pageSize=200");
            req.Headers.Add("x-goog-api-key", key);
            req.Timeout = 30000;
            string text;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) text = sr.ReadToEnd();
            var obj = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(text);
            var bad = new[] { "image", "tts", "audio", "live", "embedding", "8b", "learnlm", "robotics", "computer", "thinking", "native" };
            var candidates = new List<KeyValuePair<string, double>>();
            foreach (var m in List(obj, "models"))
            {
                string name = (Get(m, "name") as string ?? "").Replace("models/", "");
                var methods = List(m, "supportedGenerationMethods").Select(x => x as string ?? "");
                if (!methods.Contains("generateContent") || !name.StartsWith("gemini-") || !name.Contains("flash")) continue;
                if (bad.Any(b => name.Contains(b))) continue;
                var vm = Regex.Match(name, @"gemini-(\d+(\.\d+)?)");
                double v = vm.Success ? double.Parse(vm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                double score = v * 10;
                if (name.Contains("lite")) score -= 3;
                if (name.Contains("preview") || name.Contains("exp")) score -= 6;   // prefer stable models
                if (Regex.IsMatch(name, @"-\d{3}$")) score -= 0.5;   // pinned versions after the plain alias
                candidates.Add(new KeyValuePair<string, double>(name, score));
            }
            return candidates.OrderByDescending(c => c.Value).Select(c => c.Key).FirstOrDefault();
        }

        // ------------------------------------------------------------------ tiny JSON helpers
        static Dictionary<string, object> Dict(object o) { return o as Dictionary<string, object> ?? new Dictionary<string, object>(); }
        static object Get(object o, string k) { var d = o as Dictionary<string, object>; object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        static IEnumerable<object> List(object o, string k)
        {
            var v = Get(o, k) as IEnumerable;
            if (v == null || v is string) return new object[0];
            return v.Cast<object>();
        }
    }
}
