using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace G14Guardian
{
    // Everything here can be changed by editing settings.json (tray menu > Edit settings).
    // The app notices the change within a few seconds.
    public class Settings
    {
        // Temperatures in °C
        public int CpuWarn = 90;           // "warm" - counts toward the take-a-break timer
        public int CpuHot = 95;            // "hot" - alert if it stays here for HotSeconds
        public int GpuWarn = 80;
        public int GpuHot = 87;
        public int HotSeconds = 60;
        public int BreakMinutes = 10;      // warm for this long without a breather => suggest a break

        public int RamWarnPercent = 90;
        public int AlertCooldownMinutes = 10;
        public bool WatchBusyWhileIdle = true;   // flags apps working hard while you're away
        public bool WarnUltimateOnBattery = true;

        public int PollSeconds = 3;
        public int LogDays = 7;

        // ---- Notifications: small 3-second pop-ups, nothing goes to the Windows notification centre ----
        public int ToastSeconds = 3;
        public bool HeatPopups = true;            // CPU/GPU at the limit, fans stopped, time for a break
        public int HeatPopupCooldownMinutes = 30;
        public bool SecurityPopups = true;        // antivirus off, threat found, new program set to auto-start, dangerous link copied
        public int FreezeReminderHours = 10;      // reminder while a freeze problem on the Fix list is still open
        public bool QuietWhileGaming = true;      // hold pop-ups (except heat) while a full-screen game runs
        public bool WatchCopiedLinks = true;      // check links you copy; pop up only if one looks like a fake site

        // ---- Assistant ----
        // Provider is picked from the key you paste: AIza... = Gemini, sk-ant-... = Claude, sk-... = OpenAI
        public string Provider = "auto";
        public string GeminiModel = "gemini-2.5-flash";   // replaced automatically if Google retires it
        public string OpenAiModel = "gpt-4.1-mini";
        public string Model = "claude-sonnet-5-5";        // Claude model
        public string ApiKeyProtected = "";      // encrypted with Windows DPAPI, only readable by your Windows account

        public string ActiveProvider()
        {
            string p = (Provider ?? "auto").ToLowerInvariant();
            if (p == "gemini" || p == "openai" || p == "anthropic") return p;
            return DetectProvider(GetApiKey());
        }

        public static string DetectProvider(string key)
        {
            key = (key ?? "").Trim();
            if (key.StartsWith("AIza")) return "gemini";
            if (key.StartsWith("sk-ant-")) return "anthropic";
            if (key.StartsWith("sk-")) return "openai";
            return key.Length > 0 ? "gemini" : "";
        }

        public string ActiveModel()
        {
            switch (ActiveProvider())
            {
                case "openai": return OpenAiModel;
                case "anthropic": return Model;
                default: return GeminiModel;
            }
        }

        public static string ProviderName(string p)
        {
            return p == "openai" ? "OpenAI" : p == "anthropic" ? "Claude" : p == "gemini" ? "Gemini" : "none";
        }

        // Internal state (no need to edit)
        public string LastCrashCheckUtc = "";
        public string LastDriverSnapshot = "";

        // ------------------------------------------------------------------

        public static string AppDir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "G14Guardian");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string LogDir
        {
            get
            {
                string d = Path.Combine(AppDir, "logs");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string FilePath { get { return Path.Combine(AppDir, "settings.json"); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath));
                    if (s != null)
                    {
                        if (s.PollSeconds < 1) s.PollSeconds = 1;
                        return s;
                    }
                }
            }
            catch (Exception ex) { App.LogError("Could not read settings.json, using defaults", ex); }
            var d = new Settings();
            d.Save();
            return d;
        }

        public void Save()
        {
            try
            {
                string json = new JavaScriptSerializer().Serialize(this);
                File.WriteAllText(FilePath, PrettyJson(json));
            }
            catch (Exception ex) { App.LogError("Could not save settings", ex); }
        }

        public string GetApiKey()
        {
            if (string.IsNullOrEmpty(ApiKeyProtected)) return "";
            try
            {
                byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch { return ""; }
        }

        public void SetApiKey(string key)
        {
            if (string.IsNullOrEmpty(key)) { ApiKeyProtected = ""; return; }
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser);
            ApiKeyProtected = Convert.ToBase64String(data);
        }

        // ---------------- start with Windows ----------------
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool StartsWithWindows()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("G14Guardian") != null;
            }
            catch { return false; }
        }

        public static void SetStartWithWindows(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (on) k.SetValue("G14Guardian", "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --startup");
                    else k.DeleteValue("G14Guardian", false);
                }
            }
            catch (Exception ex) { App.LogError("Could not change startup setting", ex); }
        }

        // Small indenter so settings.json is readable in Notepad.
        static string PrettyJson(string json)
        {
            var sb = new StringBuilder();
            int indent = 0; bool inStr = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '"' && (i == 0 || json[i - 1] != '\\')) inStr = !inStr;
                if (inStr) { sb.Append(c); continue; }
                if (c == '{' || c == '[') { sb.Append(c).Append("\r\n"); indent++; sb.Append(new string(' ', indent * 2)); }
                else if (c == '}' || c == ']') { sb.Append("\r\n"); indent--; sb.Append(new string(' ', indent * 2)).Append(c); }
                else if (c == ',') { sb.Append(",\r\n").Append(new string(' ', indent * 2)); }
                else if (c == ':') sb.Append(": ");
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
