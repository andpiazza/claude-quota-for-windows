// Claude Quota for Windows 10 and 11
// Shows what is left of your Claude 5-hour and weekly quotas next to the clock.
//
// How it works
//   1. Every 5 minutes it runs "claude -p /usage", Claude Code's own usage command.
//      That command does not talk to a model, so it uses none of your quota.
//   2. Claude Code saves each reading, with the time it was taken, in .claude.json.
//      This app reads the numbers from there. It never opens your sign-in file.
//   3. It draws the numbers as tray icons, and shows the details when you click one.
//
// install.cmd builds this file with the C# compiler that is part of Windows. That
// compiler knows C# 5, so newer syntax such as $"..." or ?. will not build.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Claude Quota")]
[assembly: AssemblyProduct("Claude Quota")]
[assembly: AssemblyDescription("Shows your Claude 5-hour and weekly quotas next to the clock")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.6.1")]

namespace ClaudeQuota
{
    // ---- Settings you can change ---------------------------------------------------
    static class Config
    {
        public const int RefreshMinutes = 5;   // how often to ask Claude Code for new numbers
        public const int LowPercent = 15;      // at or below this percent left, the meter turns red
        public static readonly int[] AlertPercents = { 15, 5 };   // send an alert when this much is left, highest first
        public const string UsagePage = "https://claude.ai/settings/usage";
        public const string InstallPage = "https://code.claude.com/docs/en/setup";
    }
    // --------------------------------------------------------------------------------

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClaudeQuota.Quit"))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClaudeQuota.Show", out first))
            {
                bool wantsQuit = args.Contains("--quit");
                if (!first)
                {
                    // It is already running, so pass the request on to that copy.
                    Native.AllowSetForegroundWindow(-1);
                    (wantsQuit ? quit : show).Set();
                    return;
                }
                if (wantsQuit) return;

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log(e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(e.ExceptionObject);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(show, quit, args.Contains("--show")));
            }
        }

        // Unexpected errors go to error.txt next to the program. Nothing else is written there.
        static void Log(object error)
        {
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.txt"), DateTime.Now + "\r\n" + Environment.OSVersion + "\r\n" + error); }
            catch (Exception) { }
        }
    }

    // One quota: the 5-hour window, the week, or a weekly limit for one model.
    sealed class Quota
    {
        public string Name;
        public int Used;             // percent, 0 to 100
        public DateTime? ResetsAt;   // UTC; null when no window is running

        public bool HasReset { get { return ResetsAt.HasValue && DateTime.UtcNow >= ResetsAt.Value; } }
        public int UsedNow { get { return HasReset ? 0 : Used; } }
        public int Left { get { return 100 - UsedNow; } }
        public bool Low { get { return Left <= Config.LowPercent; } }
        public int Shown(bool showUsed) { return showUsed ? UsedNow : Left; }
    }

    sealed class Reading
    {
        public DateTime TakenAt;                          // UTC
        public bool TimeKnown = true;                     // older versions of Claude Code do not save the time
        public Quota FiveHour;                            // null when the plan has no such limit
        public Quota Weekly;
        public List<Quota> Others = new List<Quota>();    // weekly limits for one model

        public bool Empty { get { return FiveHour == null && Weekly == null; } }
        public TimeSpan Age { get { return DateTime.UtcNow - TakenAt; } }
    }

    enum Problem { None, NotInstalled, NotSignedIn, NotAPlan, TooOld, NoAnswer }

    sealed class CheckResult
    {
        public Reading Reading;
        public Problem Problem;
    }

    // Everything that touches Claude Code is in this class.
    static class ClaudeCode
    {
        // These would make Claude Code skip your plan sign-in, or skip asking for usage.
        // They are removed for this app's own calls only.
        static readonly string[] Unset =
        {
            "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_PROFILE",
            "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX",
            "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"
        };

        // These keep the background calls light: no hooks, plugins or MCP servers start, no session
        // is saved, and the calls do not count as sessions in usage statistics.
        static readonly string[] TurnOn =
        {
            "CLAUDE_CODE_SAFE_MODE", "CLAUDE_CODE_SKIP_PROMPT_HISTORY",
            "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING", "DISABLE_AUTOUPDATER"
        };

        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        static DateTime savedFileTime;

        // Asks Claude Code for new numbers. Takes a second or two, so call it off the UI thread.
        public static CheckResult Check()
        {
            try
            {
                string exe = Find();
                if (exe == null) return new CheckResult { Problem = Problem.NotInstalled };

                string printed = Run(exe, "-p /usage", 60);
                Reading saved = ReadSaved();

                // When Claude Code cannot reach Anthropic it can repeat old numbers without
                // saying so. The saved time shows whether these are really new.
                if (saved != null && saved.Age < TimeSpan.FromMinutes(2))
                    return new CheckResult { Reading = saved };
                if (saved == null)
                {
                    Reading fromText = ParsePrinted(printed);
                    if (fromText != null) return new CheckResult { Reading = fromText };
                }
                return new CheckResult { Reading = saved, Problem = WhyNot(exe) };
            }
            catch (Exception)
            {
                return new CheckResult { Problem = Problem.NoAnswer };
            }
        }

        static Problem WhyNot(string exe)
        {
            string status = Run(exe, "auth status", 30);
            if (Regex.IsMatch(status, "\"loggedIn\"\\s*:\\s*false")) return Problem.NotSignedIn;
            Match method = Regex.Match(status, "\"authMethod\"\\s*:\\s*\"([^\"]+)\"");
            if (method.Success && method.Groups[1].Value != "claude.ai") return Problem.NotAPlan;

            Match number = Regex.Match(Run(exe, "--version", 30), @"\d+\.\d+\.\d+");
            if (number.Success && new Version(number.Value) < new Version(2, 1, 170)) return Problem.TooOld;
            return Problem.NoAnswer;
        }

        // ---- The numbers ------------------------------------------------------------

        static string SavedFile
        {
            get
            {
                string folder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                if (string.IsNullOrEmpty(folder)) folder = Folder(Environment.SpecialFolder.UserProfile);
                return Path.Combine(folder, ".claude.json");
            }
        }

        // Claude Code may save new numbers while you work with it. This picks those up.
        public static Reading ReadSavedIfChanged()
        {
            try
            {
                DateTime time = File.GetLastWriteTimeUtc(SavedFile);
                if (time == savedFileTime) return null;
                savedFileTime = time;
                return ReadSaved();
            }
            catch (Exception) { return null; }
        }

        static Reading ReadSaved()
        {
            try
            {
                string text;
                // Sharing "Delete" matters: Claude Code replaces this file while it works.
                using (var stream = new FileStream(SavedFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();

                var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
                object saved = Get(json.DeserializeObject(text), "cachedUsageUtilization");
                object data = Get(saved, "utilization");
                if (data == null) return null;
                return FromData(data, Epoch.AddMilliseconds(Number(Get(saved, "fetchedAtMs"))));
            }
            catch (Exception) { return null; }   // missing, half-written, or not what we expect
        }

        static Reading FromData(object data, DateTime takenAt)
        {
            var reading = new Reading
            {
                TakenAt = takenAt,
                FiveHour = ToQuota("5-hour", Get(data, "five_hour"), "utilization"),
                Weekly = ToQuota("Weekly", Get(data, "seven_day"), "utilization")
            };
            var limits = Get(data, "limits") as IEnumerable;
            if (limits != null)
            {
                foreach (object limit in limits)
                {
                    string kind = Get(limit, "kind") as string;
                    if (kind == "session" && reading.FiveHour == null) reading.FiveHour = ToQuota("5-hour", limit, "percent");
                    if (kind == "weekly_all" && reading.Weekly == null) reading.Weekly = ToQuota("Weekly", limit, "percent");
                    string model = Get(Get(Get(limit, "scope"), "model"), "display_name") as string;
                    if (kind == "weekly_scoped" && model != null) AddOther(reading, model, ToQuota("", limit, "percent"));
                }
            }
            AddOther(reading, "Sonnet", ToQuota("", Get(data, "seven_day_sonnet"), "utilization"));
            AddOther(reading, "Opus", ToQuota("", Get(data, "seven_day_opus"), "utilization"));
            return reading;
        }

        static void AddOther(Reading reading, string model, Quota quota)
        {
            string name = "Weekly, " + model;
            if (quota == null || reading.Others.Any(other => other.Name == name)) return;
            quota.Name = name;
            reading.Others.Add(quota);
        }

        static Quota ToQuota(string name, object source, string percentField)
        {
            object percent = Get(source, percentField);
            if (percent == null) return null;
            var quota = new Quota { Name = name, Used = Percent(Number(percent)) };
            DateTimeOffset reset;
            if (DateTimeOffset.TryParse(Get(source, "resets_at") as string, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out reset))
                quota.ResetsAt = reset.UtcDateTime;
            return quota;
        }

        // The backup way: read what the command prints, for example
        //   Current session: 38% used . resets Dec 27, 12:33am (America/Chicago)
        //   Current week (all models): 64% used . resets Dec 30, 2pm (America/Chicago)
        static readonly Regex PrintedLine = new Regex(
            @"^\s*Current (?<what>session|week)(?:\s*\((?<model>[^)]*)\))?:\s*(?<used>\d+)% used(?:.*?resets\s+(?<when>.+?))?(?:\s*\([^()]*\))?\s*$",
            RegexOptions.Multiline);

        static readonly string[] PrintedTimes =
            { "MMM d, h:mmtt", "MMM d, htt", "MMM d, yyyy, h:mmtt", "MMM d, yyyy, htt", "h:mmtt", "htt" };

        public static Reading ParsePrinted(string text)
        {
            var reading = new Reading { TakenAt = DateTime.UtcNow, TimeKnown = false };
            foreach (Match line in PrintedLine.Matches(text))
            {
                var quota = new Quota { Used = Percent(int.Parse(line.Groups["used"].Value)), ResetsAt = ParseTime(line.Groups["when"].Value) };
                string model = line.Groups["model"].Value;
                if (line.Groups["what"].Value == "session") { quota.Name = "5-hour"; reading.FiveHour = quota; }
                else if (model == "all models" || model == "") { quota.Name = "Weekly"; reading.Weekly = quota; }
                else AddOther(reading, model.Replace(" only", ""), quota);
            }
            return reading.Empty ? null : reading;
        }

        static DateTime? ParseTime(string text)
        {
            DateTime time;
            if (!DateTime.TryParseExact(text, PrintedTimes, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out time)) return null;
            if (text.IndexOf(',') < 0) { if (time < DateTime.Now) time = time.AddDays(1); }     // only a time was given
            else if (time < DateTime.Now.AddMonths(-6)) time = time.AddYears(1);                 // "Jan 2" read in December
            return DateTime.SpecifyKind(time, DateTimeKind.Local).ToUniversalTime();
        }

        static object Get(object source, string key)
        {
            var map = source as Dictionary<string, object>;
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        static double Number(object value) { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }

        // Rounds down, the way Claude Code shows it.
        static int Percent(double used) { return (int)Math.Max(0, Math.Min(100, Math.Floor(used + 0.0001))); }

        // ---- Finding and running Claude Code -----------------------------------------

        static string Folder(Environment.SpecialFolder folder) { return Environment.GetFolderPath(folder); }

        static string Find()
        {
            string home = Folder(Environment.SpecialFolder.UserProfile);
            string roaming = Folder(Environment.SpecialFolder.ApplicationData);
            string local = Folder(Environment.SpecialFolder.LocalApplicationData);

            var folders = new List<string>
            {
                Path.Combine(home, @".local\bin"),                 // the standard installer
                Path.Combine(local, @"Microsoft\WinGet\Links"),    // winget
                Path.Combine(roaming, "npm")                       // npm
            };
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(entry => entry.Trim(' ', '"')));
            foreach (string folder in folders)
            {
                string found = FindIn(folder);
                if (found != null) return found;
            }

            // Copies that the Claude desktop app and the code editors keep for themselves.
            var copies = new List<string>();
            AddCopies(copies, Path.Combine(roaming, @"Claude\claude-code"), "*", "claude.exe");
            foreach (string package in Folders(Path.Combine(local, "Packages"), "Claude_*"))
                AddCopies(copies, Path.Combine(package, @"LocalCache\Roaming\Claude\claude-code"), "*", "claude.exe");
            foreach (string editor in new[] { ".vscode", ".vscode-insiders", ".cursor", ".windsurf" })
                AddCopies(copies, Path.Combine(home, editor, "extensions"), "anthropic.claude-code-*", @"resources\native-binary\claude.exe");
            return copies.OrderByDescending(VersionInPath).FirstOrDefault();
        }

        static string FindIn(string folder)
        {
            try
            {
                if (folder == "" || !Directory.Exists(folder)) return null;
                string exe = Path.Combine(folder, "claude.exe");
                if (IsClaudeCode(exe)) return exe;
                exe = Path.Combine(folder, @"node_modules\@anthropic-ai\claude-code\bin\claude.exe");   // npm
                if (IsClaudeCode(exe)) return exe;
                string script = Path.Combine(folder, "claude.cmd");
                return File.Exists(script) ? script : null;
            }
            catch (Exception) { return null; }   // an odd entry in PATH
        }

        static void AddCopies(List<string> list, string root, string pattern, string file)
        {
            list.AddRange(Folders(root, pattern).Select(folder => Path.Combine(folder, file)).Where(IsClaudeCode));
        }

        static string[] Folders(string root, string pattern)
        {
            try { return Directory.Exists(root) ? Directory.GetDirectories(root, pattern) : new string[0]; }
            catch (Exception) { return new string[0]; }
        }

        static Version VersionInPath(string path)
        {
            Match match = Regex.Match(path, @"\d+\.\d+\.\d+", RegexOptions.RightToLeft);
            return match.Success ? new Version(match.Value) : new Version(0, 0);
        }

        // The Claude desktop app is also called claude.exe, and must not be opened by mistake.
        // Claude Code is a console program and the desktop app is not, which the file header tells.
        static bool IsClaudeCode(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    stream.Position = 0x3C;
                    stream.Position = reader.ReadInt32() + 0x5C;
                    return reader.ReadInt16() == 3;
                }
            }
            catch (Exception) { return false; }
        }

        static ProcessStartInfo Command(string exe, string arguments, bool background)
        {
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = false,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory   // a neutral folder, not one of your projects
            };
            foreach (string name in Unset) info.EnvironmentVariables.Remove(name);
            if (background) foreach (string name in TurnOn) info.EnvironmentVariables[name] = "1";
            return info;
        }

        static string Shell { get { return Path.Combine(Environment.SystemDirectory, "cmd.exe"); } }

        // Runs Claude Code without a window and returns what it printed.
        static string Run(string exe, string arguments, int timeoutSeconds)
        {
            bool script = !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            ProcessStartInfo info = script
                ? Command(Shell, "/d /s /c \"\"" + exe + "\" " + arguments + "\"", true)
                : Command(exe, arguments, true);
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;

            var output = new StringBuilder();
            using (var process = new Process { StartInfo = info })
            {
                process.OutputDataReceived += (sender, e) => { if (e.Data != null) lock (output) output.Append(e.Data).Append('\n'); };
                process.ErrorDataReceived += (sender, e) => { };
                process.Start();
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(timeoutSeconds * 1000))
                {
                    StopTree(process.Id);
                    return "";
                }
                process.WaitForExit();   // lets the last lines arrive
            }
            lock (output) return output.ToString();
        }

        static void StopTree(int id)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/t /f /pid " + id)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (Process.Start(info)) { }
        }

        // Opens a normal console window for the commands that need you: signing in and updating.
        public static void RunInWindow(string arguments, string title, Action done)
        {
            string exe = Find();
            if (exe == null) return;
            ProcessStartInfo info = Command(Shell, "/d /s /c \"title " + title + " & \"" + exe + "\" " + arguments + " & echo. & pause\"", false);
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.Exited += (sender, e) => { process.Dispose(); done(); };
            process.Start();
        }
    }

    // The tray icons, and the part that decides when to refresh.
    sealed class TrayApp : ApplicationContext
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly int[] RetryMinutes = { 1, 5, 10, 20 };

        readonly QuotaPanel panel = new QuotaPanel();
        readonly TrayIcon first, second;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly MenuItem showUsedItem, oneIconItem, periodicItem, alertsItem, startupItem, signInItem;
        readonly List<RegisteredWaitHandle> listeners = new List<RegisteredWaitHandle>();   // they stop working if they are not kept

        Reading reading;
        Problem problem;
        bool busy, locked, showUsed, oneIcon;
        int failures, visibilityTries;
        DateTime nextCheck = DateTime.MinValue;

        public TrayApp(WaitHandle show, WaitHandle quit, bool showNow)
        {
            showUsed = Settings.Get("ShowUsed");
            oneIcon = Settings.Get("OneIcon");

            showUsedItem = new MenuItem("Show percent used", (s, e) => { showUsed = !showUsed; Settings.Set("ShowUsed", showUsed); Render(); });
            oneIconItem = new MenuItem("Combine in one icon", (s, e) => { oneIcon = !oneIcon; Settings.Set("OneIcon", oneIcon); Render(); });
            periodicItem = new MenuItem("Check every " + Config.RefreshMinutes + " minutes", (s, e) => SetPeriodic(!Periodic));
            alertsItem = new MenuItem("Alert me when a quota is low", (s, e) => Settings.Set("AlertsOff", !Settings.Get("AlertsOff")));
            startupItem = new MenuItem("Start with Windows", (s, e) => { StartsWithWindows = !StartsWithWindows; });
            signInItem = new MenuItem("Sign in to Claude Code", (s, e) => SignIn());
            var menu = new ContextMenu(new[]
            {
                new MenuItem("Refresh now", (s, e) => CheckNow()),
                new MenuItem("Open usage page", (s, e) => Open(Config.UsagePage)),
                signInItem,
                new MenuItem("-"),
                showUsedItem, oneIconItem, periodicItem, alertsItem, startupItem,
                new MenuItem("-"),
                new MenuItem("Quit", (s, e) => Quit())
            });
            menu.Popup += (s, e) =>
            {
                showUsedItem.Checked = showUsed;
                oneIconItem.Checked = oneIcon;
                periodicItem.Checked = Periodic;
                alertsItem.Checked = !Settings.Get("AlertsOff");
                startupItem.Checked = StartsWithWindows;
                signInItem.Visible = problem != Problem.None && problem != Problem.NotInstalled;
            };

            first = new TrayIcon(menu, TogglePanel, () => ShowPanel(Corner()));
            second = new TrayIcon(menu, TogglePanel, () => ShowPanel(Corner()));
            panel.RefreshLink.LinkClicked += (s, e) => CheckNow();
            panel.PageLink.LinkClicked += (s, e) => { panel.Hide(); Open(Config.UsagePage); };
            panel.ActionLink.LinkClicked += (s, e) => { panel.Hide(); Act(); };

            IntPtr handle = panel.Handle;   // creates the window now, so BeginInvoke works below
            Listen(show, () => { ShowPanel(Corner()); });
            Listen(quit, Quit);
            SystemEvents.UserPreferenceChanged += OnLookChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            timer.Tick += (s, e) => Tick();
            timer.Interval = 3000;
            timer.Start();
            CheckNow();
            if (showNow || !Settings.Get("Started"))   // open by itself the first time
            {
                Settings.Set("Started", true);
                panel.BeginInvoke(new Action(() => ShowPanel(Corner())));
            }
        }

        void Listen(WaitHandle signal, Action action)
        {
            listeners.Add(ThreadPool.RegisterWaitForSingleObject(signal, (state, timedOut) => panel.BeginInvoke(action), null, Timeout.Infinite, false));
        }

        // ---- Refreshing ---------------------------------------------------------------

        // With periodic checks off, the app checks once when it starts, when you open the panel, and when you ask.
        static bool Periodic { get { return !Settings.Get("PeriodicOff"); } }

        void SetPeriodic(bool on)
        {
            Settings.Set("PeriodicOff", !on);
            nextCheck = DateTime.MaxValue;
            if (on) CheckNow();
            else Render();
        }

        async void Tick()
        {
            if (!Settings.Get("AskedToShowIcons") && visibilityTries++ < 5) ShowIconsNextToClock();
            else timer.Interval = 20000;

            if (!busy && (reading == null || reading.Age.TotalMinutes > 1))
            {
                Reading saved = await Task.Run(() => ClaudeCode.ReadSavedIfChanged());
                bool newer = saved != null && saved.Age.TotalMinutes < Config.RefreshMinutes && (reading == null || saved.TakenAt > reading.TakenAt);
                if (newer && !busy) Accept(saved, Problem.None);
            }
            if (!busy && !locked && DateTime.UtcNow >= nextCheck) CheckNow();
            else Render();
        }

        async void CheckNow()
        {
            if (busy) return;
            busy = true;
            CheckResult result;
            try
            {
                Render();
                result = await Task.Run(() => ClaudeCode.Check());
            }
            finally { busy = false; }
            Accept(result.Reading ?? reading, result.Problem);
        }

        void Accept(Reading newReading, Problem newProblem)
        {
            reading = newReading;
            problem = newProblem;
            failures = problem == Problem.None ? 0 : failures + 1;

            // Normally every 5 minutes. After a failure try again soon, then less and less often.
            // When a quota is about to reset, look again just after that.
            int minutes = Config.RefreshMinutes;
            if (problem != Problem.None) minutes = RetryMinutes[Math.Min(failures, RetryMinutes.Length) - 1];
            if (problem != Problem.None && problem != Problem.NoAnswer) minutes = Math.Min(minutes, Config.RefreshMinutes);
            nextCheck = DateTime.UtcNow.AddMinutes(minutes);
            if (reading != null && problem == Problem.None)
            {
                foreach (Quota quota in new[] { reading.FiveHour, reading.Weekly })
                {
                    if (quota == null || quota.ResetsAt == null || quota.HasReset) continue;
                    DateTime afterReset = quota.ResetsAt.Value.AddSeconds(20);
                    if (afterReset < nextCheck) nextCheck = afterReset;
                }
            }
            if (!Periodic) nextCheck = DateTime.MaxValue;
            if (problem == Problem.None && !Settings.Get("AskedToShowIcons")) { visibilityTries = 0; timer.Interval = 3000; }
            Render();
            if (reading != null && problem == Problem.None) SendAlerts();
        }

        // One alert per level (15% and 5% left) for each quota window, also after a restart.
        void SendAlerts()
        {
            var lines = new List<string>();
            foreach (Quota quota in new[] { reading.FiveHour, reading.Weekly })
            {
                if (quota == null || quota.HasReset) continue;
                string name = "Alerted " + quota.Name;
                int[] levels = Config.AlertPercents.Where(percent => quota.Left <= percent).ToArray();
                if (levels.Length == 0) { Settings.SetText(name, ""); continue; }

                // Remembered as "level|reset time". The reset time can shift by a moment between readings.
                int level = levels.Min(), oldLevel;
                long window = quota.ResetsAt.HasValue ? quota.ResetsAt.Value.Ticks : 0, oldWindow;
                string[] old = Settings.GetText(name).Split('|');
                if (old.Length == 2 && int.TryParse(old[0], out oldLevel) && long.TryParse(old[1], out oldWindow)
                    && Math.Abs(window - oldWindow) < TimeSpan.TicksPerHour && oldLevel <= level) continue;

                if (Settings.Get("AlertsOff")) continue;
                Settings.SetText(name, level + "|" + window);
                lines.Add(quota.Name + ": " + quota.Shown(showUsed) + (showUsed ? "% used. " : "% left. ") + (quota.ResetsAt.HasValue ? Words.Reset(quota) + "." : ""));
            }
            if (lines.Count > 0) (first.Visible ? first : second).Alert(lines.Count > 1 ? "Claude quotas are low" : "Claude quota is low", string.Join("\n", lines));
        }

        void CheckIfOlderThan(double minutes)
        {
            if (problem != Problem.None || reading == null || reading.Age.TotalMinutes > minutes) CheckNow();
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            locked = e.Reason == SessionSwitchReason.SessionLock;
            if (e.Reason == SessionSwitchReason.SessionUnlock && Periodic) CheckIfOlderThan(2);
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && Periodic) nextCheck = DateTime.UtcNow.AddSeconds(10);   // gives the network time to come back
        }

        void OnLookChanged(object sender, UserPreferenceChangedEventArgs e) { Render(); }
        void OnDisplayChanged(object sender, EventArgs e) { Render(); }

        // ---- What you see -------------------------------------------------------------

        void Render()
        {
            // Numbers are only shown when they can be trusted. If Claude Code is signed out,
            // the last ones may belong to a window that is long gone.
            Reading usable = problem == Problem.None || problem == Problem.NoAnswer ? reading : null;
            Quota five = usable == null ? null : usable.FiveHour, week = usable == null ? null : usable.Weekly;
            bool faded = usable != null && usable.Age.TotalMinutes > 20;
            Theme theme = Theme.Current();
            int size = 16 * Native.DpiAt(Point.Empty) / 96;

            if (five == null && week == null)
            {
                bool act = problem != Problem.None && problem != Problem.NoAnswer;
                first.Set(theme, size, "Claude Quota\n" + ShortStatus(usable), faded, new Mark(act ? "!" : "-", 0, theme.FiveHour, false));
                second.Hide();
            }
            else if (oneIcon && five != null && week != null)
            {
                first.Set(theme, size, Tip(five) + "\n" + Tip(week), faded, ToMark(five, theme.FiveHour, theme), ToMark(week, theme.Weekly, theme));
                second.Hide();
            }
            else
            {
                if (five == null) first.Hide();
                else first.Set(theme, size, LongTip(five, faded), faded, ToMark(five, theme.FiveHour, theme));
                if (week == null) second.Hide();
                else second.Set(theme, size, LongTip(week, faded), faded, ToMark(week, theme.Weekly, theme));
            }
            panel.Update(theme, usable, problem, busy, showUsed, nextCheck);
        }

        Mark ToMark(Quota quota, Color color, Theme theme)
        {
            int shown = quota.Shown(showUsed);
            return new Mark(shown.ToString(CultureInfo.InvariantCulture), shown, quota.Low ? theme.Low : color, quota.Low);
        }

        string Tip(Quota quota)
        {
            string text = quota.Name + ": " + quota.Shown(showUsed) + (showUsed ? "% used" : "% left");
            return quota.ResetsAt == null || quota.HasReset ? text : text + " (" + Words.Span(quota.ResetsAt.Value - DateTime.UtcNow) + ")";
        }

        string LongTip(Quota quota, bool old)
        {
            string text = "Claude " + quota.Name.ToLowerInvariant() + ": " + quota.Shown(showUsed) + (showUsed ? "% used" : "% left");
            if (old) return text + "\nAs of " + Words.Past(reading.TakenAt);
            return quota.ResetsAt == null || quota.HasReset ? text : text + "\nResets " + Words.When(quota.ResetsAt.Value);
        }

        string ShortStatus(Reading usable)
        {
            switch (problem)
            {
                case Problem.NotInstalled: return "Claude Code not found";
                case Problem.NotSignedIn: return "Claude Code is not signed in";
                case Problem.NotAPlan: return "Not signed in with a Claude plan";
                case Problem.TooOld: return "Claude Code needs an update";
                case Problem.NoAnswer: return "No numbers yet";
                default: return usable == null ? "Checking" : "No quotas on this account";
            }
        }

        void TogglePanel()
        {
            // Clicking the icon while the panel is open closes the panel first, so do not open it again.
            if (panel.Visible || (DateTime.UtcNow - panel.HiddenAt).TotalMilliseconds < 400) panel.Hide();
            else ShowPanel(Cursor.Position);
        }

        void ShowPanel(Point near)
        {
            CheckIfOlderThan(1.5);
            Render();
            panel.ShowNear(near);
        }

        static Point Corner()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            return new Point(area.Right - 1, area.Bottom - 1);
        }

        // Windows 11 puts new tray icons behind the ^ arrow. This asks it, once, to show them
        // next to the clock. If you hide them later in Windows settings, they stay hidden.
        void ShowIconsNextToClock()
        {
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    if (root == null) return;   // Windows 10
                    string exe = "\\" + Path.GetFileName(Path.GetDirectoryName(Application.ExecutablePath)) + "\\" + Path.GetFileName(Application.ExecutablePath);
                    int found = 0;
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using (RegistryKey key = root.OpenSubKey(name, true))
                        {
                            string path = key == null ? null : key.GetValue("ExecutablePath") as string;
                            if (path == null || !path.EndsWith(exe, StringComparison.OrdinalIgnoreCase)) continue;
                            key.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
                            found++;
                        }
                    }
                    if (found >= 2) Settings.Set("AskedToShowIcons", true);
                }
            }
            catch (Exception) { }   // not worth stopping for; you can still drag the icons out
        }

        // ---- Actions ------------------------------------------------------------------

        void Act()
        {
            if (problem == Problem.NotInstalled) Open(Config.InstallPage);
            else if (problem == Problem.TooOld) InWindow("update", "Update Claude Code");
            else SignIn();
        }

        void SignIn() { InWindow("auth login", "Sign in to Claude Code"); }

        void InWindow(string arguments, string title)
        {
            try { ClaudeCode.RunInWindow(arguments, title, () => panel.BeginInvoke(new Action(CheckNow))); }
            catch (Exception) { }
        }

        static void Open(string page)
        {
            try { Process.Start(page); }
            catch (Exception) { }   // no default browser
        }

        static bool StartsWithWindows
        {
            get { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey)) return key != null && key.GetValue("ClaudeQuota") != null; }
            set
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) key.SetValue("ClaudeQuota", "\"" + Application.ExecutablePath + "\"");
                    else key.DeleteValue("ClaudeQuota", false);
                }
            }
        }

        void Quit()
        {
            timer.Stop();
            SystemEvents.UserPreferenceChanged -= OnLookChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            first.Dispose();
            second.Dispose();
            ExitThread();
        }
    }

    // One number with its bar, as drawn in a tray icon.
    sealed class Mark
    {
        public readonly string Text;
        public readonly int Percent;
        public readonly Color Color;
        public readonly bool Low;

        public Mark(string text, int percent, Color color, bool low) { Text = text; Percent = percent; Color = color; Low = low; }
        public override string ToString() { return Text + "/" + Percent + "/" + Color.ToArgb(); }
    }

    sealed class TrayIcon : IDisposable
    {
        readonly NotifyIcon icon = new NotifyIcon();
        string drawn;
        IntPtr handle;

        public TrayIcon(ContextMenu menu, Action clicked, Action alertClicked)
        {
            icon.ContextMenu = menu;
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) clicked(); };
            icon.BalloonTipClicked += (s, e) => alertClicked();
        }

        public bool Visible { get { return icon.Visible; } }

        // Windows 10 and 11 show this as a normal notification.
        public void Alert(string title, string text) { icon.ShowBalloonTip(10000, title, text, ToolTipIcon.Warning); }

        public void Set(Theme theme, int size, string tip, bool faded, params Mark[] marks)
        {
            string wanted = string.Join("|", marks.Select(mark => mark.ToString())) + "|" + size + "|" + theme.Ink.ToArgb() + "|" + faded;
            if (wanted != drawn)
            {
                using (Bitmap picture = Draw(theme, size, faded, marks))
                {
                    IntPtr old = handle;
                    handle = picture.GetHicon();
                    icon.Icon = Icon.FromHandle(handle);
                    if (old != IntPtr.Zero) Native.DestroyIcon(old);
                }
                drawn = wanted;
            }
            if (tip.Length > 63) tip = tip.Substring(0, 63);   // the most Windows Forms accepts
            if (icon.Text != tip) icon.Text = tip;
            icon.Visible = true;
        }

        public void Hide() { icon.Visible = false; }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
            if (handle != IntPtr.Zero) Native.DestroyIcon(handle);
        }

        // ---- Drawing --------------------------------------------------------------------
        // The digits are drawn pixel by pixel, so they stay sharp at 16 pixels.

        public static Bitmap Draw(Theme theme, int size, bool faded, params Mark[] marks)
        {
            var picture = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            Color ink = faded ? theme.FadedInk : theme.Ink;
            if (marks.Length == 2)
            {
                // Two rows: 5-hour above, weekly below. There is no room for bars.
                int row = (size - 2) / 2;
                DrawText(picture, marks[0].Text, 0, row, Math.Max(1, (int)Math.Round(row * 0.15)), marks[0].Low && !faded ? marks[0].Color : ink);
                DrawText(picture, marks[1].Text, size - row, row, Math.Max(1, (int)Math.Round(row * 0.15)), marks[1].Low && !faded ? marks[1].Color : ink);
                return picture;
            }
            int bar = (int)Math.Round(size * 0.19), gap = Math.Max(2, (int)Math.Round(size * 0.09)), height = size - bar - gap;
            DrawText(picture, marks[0].Text, 0, height, Math.Max(2, (int)Math.Round(height * 0.17)), ink);
            int filled = marks[0].Percent == 0 ? 0 : Math.Max(1, (int)Math.Round(size * marks[0].Percent / 100.0));
            Color fill = faded ? theme.FadedInk : marks[0].Color;
            for (int x = 0; x < size; x++)
                for (int y = size - bar; y < size; y++)
                    picture.SetPixel(x, y, x < filled ? fill : theme.IconTrack);
            return picture;
        }

        static void DrawText(Bitmap picture, string text, int top, int height, int stroke, Color color)
        {
            int size = picture.Width, space = Math.Max(2, (int)Math.Round(size * 0.1));
            int width = Math.Min((size - space) / 2, (int)Math.Round(height * 0.86));
            int one = 0;
            if (text.Length > 2)   // "100" needs narrower digits
            {
                space = Math.Max(1, space / 2);
                one = stroke + Math.Max(1, stroke / 2) + (stroke == 1 ? 1 : 0);
                width = Math.Min(width, (size - one - 2 * space) / 2);
            }
            int side = width - 2 * (stroke + 1) >= stroke + 1 ? stroke + 1 : stroke;   // upright strokes, thicker when there is room
            one = text.Length > 2 ? Math.Max(one, side + 1) : Math.Min(width, 2 * side);

            int total = text.Sum(c => (c == '1' ? one : width) + space) - space;
            int left = (size - total) / 2;
            foreach (char c in text)
            {
                int wide = c == '1' ? one : width;
                for (int x = 0; x < wide; x++)
                    for (int y = 0; y < height; y++)
                        if (Inked(c, x, y, wide, height, side, stroke) && left + x >= 0 && left + x < size)
                            picture.SetPixel(left + x, top + y, color);
                left += wide + space;
            }
        }

        // Is the pixel at x, y part of this character?
        static bool Inked(char c, int x, int y, int width, int height, int side, int stroke)
        {
            int middle = (height - stroke) / 2, round = Math.Max(1, stroke / 2 + (stroke > 2 ? 1 : 0));
            bool left = x < side, right = x >= width - side;
            bool top = y < stroke, center = y >= middle && y < middle + stroke, bottom = y >= height - stroke;
            bool upper = y < middle + stroke, lower = y >= middle;

            // Round the outer corners of the curved digits.
            int corner = Math.Min(x, width - 1 - x) + Math.Min(y, height - 1 - y);
            if (corner < round && (y < height / 2 ? "023689" : "035689").IndexOf(c) >= 0) return false;

            switch (c)
            {
                case '0': return left || right || top || bottom;
                case '1': return right || (x >= width - 2 * side && y >= stroke && y < 2 * stroke);
                case '2': return top || center || bottom || (right && upper) || (left && lower);
                case '3': return top || center || bottom || right;
                case '4': return center || right || (left && upper);
                case '5': return top || center || bottom || (left && upper) || (right && lower);
                case '6': return top || center || bottom || left || (right && lower);
                case '7': return top || right;
                case '8': return top || center || bottom || left || right;
                case '9': return top || center || bottom || right || (left && upper);
                case '-': return center;
                case '!': return Math.Abs(2 * x - width + 1) < side + 1 && (y < height - 2 * stroke - 1 || y >= height - stroke);
                default: return false;
            }
        }
    }

    // The panel that opens when you click an icon.
    sealed class QuotaPanel : Form
    {
        const int Wide = 328, Margins = 18;

        public readonly LinkLabel RefreshLink = new LinkLabel(), PageLink = new LinkLabel(), ActionLink = new LinkLabel();
        public DateTime HiddenAt;

        Theme theme = Theme.Current();
        Reading reading;
        Problem problem;
        bool busy, showUsed, growsUp = true;
        DateTime nextCheck;
        float scale;
        Font title, big, normal, small;

        public QuotaPanel()
        {
            Text = "Claude Quota";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            foreach (LinkLabel link in new[] { ActionLink, RefreshLink, PageLink })
            {
                link.AutoSize = true;
                link.LinkBehavior = LinkBehavior.HoverUnderline;
                link.Margin = link.Padding = Padding.Empty;
                Controls.Add(link);
            }
            RefreshLink.Text = "Refresh";
            PageLink.Text = "Usage page";
            SetScale(1);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x80;   // tool window: keeps it out of Alt+Tab
                if (!Native.IsWindows11) p.ClassStyle |= 0x20000;   // a shadow; Windows 11 adds its own
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.RoundCorners(Handle);    // Windows 11 only; Windows 10 ignores it
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Hide(); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (!Visible) HiddenAt = DateTime.UtcNow; }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Escape) Hide(); }

        int S(double value) { return (int)Math.Round(value * scale); }

        void SetScale(float newScale)
        {
            if (newScale == scale) return;
            scale = newScale;
            foreach (Font old in new[] { title, big, normal, small }) if (old != null) old.Dispose();
            title = new Font("Segoe UI Semibold", S(15), FontStyle.Regular, GraphicsUnit.Pixel);
            big = new Font("Segoe UI Semibold", S(21), FontStyle.Regular, GraphicsUnit.Pixel);
            normal = new Font("Segoe UI", S(14), FontStyle.Regular, GraphicsUnit.Pixel);
            small = new Font("Segoe UI", S(12), FontStyle.Regular, GraphicsUnit.Pixel);
            RefreshLink.Font = PageLink.Font = small;
            ActionLink.Font = normal;
        }

        public void Update(Theme newTheme, Reading newReading, Problem newProblem, bool isBusy, bool used, DateTime next)
        {
            theme = newTheme;
            reading = newReading;
            problem = newProblem;
            busy = isBusy;
            showUsed = used;
            nextCheck = next;
            if (Visible) Arrange();
        }

        public void ShowNear(Point point)
        {
            SetScale(Native.DpiAt(point) / 96f);
            Rectangle area = Screen.FromPoint(point).WorkingArea;
            growsUp = point.Y > area.Top + area.Height / 2;
            Arrange();
            int gap = S(12);
            int x = Math.Min(Math.Max(point.X - Width / 2, area.Left + gap), area.Right - Width - gap);
            Location = new Point(x, growsUp ? area.Bottom - Height - gap : area.Top + gap);
            Show();
            Activate();
        }

        void Arrange()
        {
            BackColor = theme.Surface;
            foreach (LinkLabel link in new[] { ActionLink, RefreshLink, PageLink })
            {
                link.BackColor = theme.Surface;
                link.LinkColor = link.VisitedLinkColor = theme.Link;
                link.ActiveLinkColor = theme.Ink;
                link.DisabledLinkColor = theme.Soft;
            }
            RefreshLink.Text = busy ? "Refreshing" : "Refresh";
            RefreshLink.Enabled = !busy;
            ActionLink.Text = problem == Problem.NotInstalled ? "Get Claude Code" : problem == Problem.TooOld ? "Update Claude Code" : "Sign in";
            ActionLink.Visible = problem != Problem.None && problem != Problem.NoAnswer;
            AccessibleName = "Claude Quota. " + string.Join(" ", Rows().Select(q => q.Name + ": " + Figure(q) + ". " + Words.Reset(q)));

            int height;
            using (Graphics g = CreateGraphics()) height = Lay(g, false);
            int bottom = Bottom;
            Size = new Size(S(Wide), height);
            if (Visible && growsUp) Top = bottom - height;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Lay(e.Graphics, true);
            if (!Native.IsWindows11)
                using (var pen = new Pen(theme.Border)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        IEnumerable<Quota> Rows()
        {
            if (reading == null) yield break;
            if (reading.FiveHour != null) yield return reading.FiveHour;
            if (reading.Weekly != null) yield return reading.Weekly;
            foreach (Quota other in reading.Others) yield return other;
        }

        string Figure(Quota quota) { return quota.Shown(showUsed) + (showUsed ? "% used" : "% left"); }

        // Works from top to bottom. With paint off it only measures and places the links,
        // so the size and the drawing can never disagree. Returns the height.
        int Lay(Graphics g, bool paint)
        {
            int left = S(Margins), right = S(Wide) - left, width = right - left, y = S(15);

            Write(g, paint, "Claude quota", title, theme.Ink, left, y, false);
            y += S(33);

            string message = Message();
            if (message != null)
            {
                y += WriteWrapped(g, paint, message, normal, theme.Ink, left, y, width) + S(8);
                if (problem != Problem.None && problem != Problem.NoAnswer)
                {
                    if (!paint) ActionLink.Location = new Point(left - S(3), y);
                    y += S(24);
                }
                y += S(6);
            }

            foreach (Quota quota in Rows())
            {
                bool main = quota == reading.FiveHour || quota == reading.Weekly;
                Color color = quota.Low ? theme.Low : quota == reading.FiveHour ? theme.FiveHour : theme.Weekly;
                int baseline = y + S(main ? 20 : 13);
                string unit = showUsed ? " used" : " left";
                int unitWidth = WidthOf(g, unit, main ? normal : small);
                Font figure = main ? big : small;
                Write(g, paint, quota.Name, main ? normal : small, main ? theme.Ink : theme.Soft, left, baseline - Ascent(main ? normal : small), false);
                Write(g, paint, unit, main ? normal : small, theme.Soft, right, baseline - Ascent(main ? normal : small), true);
                Write(g, paint, quota.Shown(showUsed) + "%", figure, main ? theme.Ink : theme.Soft, right - unitWidth, baseline - Ascent(figure), true);
                y = baseline + S(main ? 9 : 7);
                int thick = S(main ? 8 : 4);
                if (paint) Meter(g, new Rectangle(left, y, width, thick), quota.Shown(showUsed), color);
                y += thick;
                if (main)
                {
                    y += S(7);
                    Write(g, paint, Words.Reset(quota), small, theme.Soft, left, y, false);
                    y += S(16);
                }
                y += S(main ? 16 : 11);
            }

            if (paint) using (var pen = new Pen(theme.Line)) g.DrawLine(pen, left, y, right, y);
            y += S(11);
            Write(g, paint, Footer(), small, theme.Soft, left, y, false);
            if (!paint)
            {
                PageLink.Location = new Point(right + S(3) - PageLink.PreferredWidth, y);
                RefreshLink.Location = new Point(PageLink.Left - S(10) - RefreshLink.PreferredWidth, y);
            }
            return y + S(16) + S(13);
        }

        string Message()
        {
            switch (problem)
            {
                case Problem.NotInstalled: return "Claude Code for Windows isn't on this PC. This app gets its numbers from it, so install it first.";
                case Problem.NotSignedIn: return "Claude Code isn't signed in. Sign in with your Claude plan to see your quotas.";
                case Problem.NotAPlan: return "Claude Code isn't signed in with a Claude plan. Quotas come with a plan, so sign in with yours.";
                case Problem.TooOld: return "This version of Claude Code is too old to report your quotas.";
                case Problem.NoAnswer:
                    if (reading == null) return "Claude Code couldn't get your numbers. " + (nextCheck == DateTime.MaxValue ? "Click Refresh to try again." : "The next try is at " + Words.Clock(nextCheck) + ".");
                    return reading.Age.TotalMinutes < Config.RefreshMinutes * 2 ? null
                        : "Couldn't refresh. These numbers are from " + Words.Past(reading.TakenAt) + ".";
                default:
                    if (reading == null) return "Asking Claude Code for your numbers...";
                    return reading.Empty ? "This account has no 5-hour or weekly quota." : null;
            }
        }

        string Footer()
        {
            if (reading == null) return "";
            return reading.TimeKnown ? "Updated " + Words.Past(reading.TakenAt) : "From Claude Code";
        }

        void Meter(Graphics g, Rectangle area, int percent, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath track = Pill(area))
            using (var brush = new SolidBrush(Color.FromArgb(60, color))) g.FillPath(brush, track);
            if (percent > 0)
            {
                area.Width = Math.Max(area.Height, (int)Math.Round(area.Width * percent / 100.0));
                using (GraphicsPath bar = Pill(area))
                using (var brush = new SolidBrush(color)) g.FillPath(brush, bar);
            }
            g.SmoothingMode = SmoothingMode.None;
        }

        static GraphicsPath Pill(Rectangle r)
        {
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, r.Height, r.Height, 90, 180);
            path.AddArc(r.Right - r.Height, r.Y, r.Height, r.Height, 270, 180);
            path.CloseFigure();
            return path;
        }

        const TextFormatFlags Plain = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const TextFormatFlags Wrapped = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;

        static int WidthOf(Graphics g, string text, Font font) { return TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue), Plain).Width; }

        static int Ascent(Font font) { return (int)Math.Round(font.Size * font.FontFamily.GetCellAscent(font.Style) / font.FontFamily.GetEmHeight(font.Style)); }

        void Write(Graphics g, bool paint, string text, Font font, Color color, int x, int y, bool rightAligned)
        {
            if (paint) TextRenderer.DrawText(g, text, font, new Point(rightAligned ? x - WidthOf(g, text, font) : x, y), color, theme.Surface, Plain);
        }

        int WriteWrapped(Graphics g, bool paint, string text, Font font, Color color, int x, int y, int width)
        {
            int height = TextRenderer.MeasureText(g, text, font, new Size(width, int.MaxValue), Wrapped).Height;
            if (paint) TextRenderer.DrawText(g, text, font, new Rectangle(x, y, width, height), color, theme.Surface, Wrapped);
            return height;
        }
    }

    static class Words
    {
        public static string Span(TimeSpan time)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(time.TotalMinutes)), hours = minutes / 60;
            if (hours >= 24) return hours / 24 + "d " + hours % 24 + "h";
            return hours > 0 ? hours + "h " + minutes % 60 + "m" : minutes + "m";
        }

        // Reset times arrive as 1:59:59.97, so round to the nearest minute.
        static DateTime Local(DateTime utc) { return utc.AddSeconds(30).ToLocalTime(); }

        public static string Clock(DateTime utc) { return Local(utc).ToString("t"); }

        public static string When(DateTime utc)
        {
            return (utc - DateTime.UtcNow).TotalHours < 24 ? "at " + Clock(utc) : Local(utc).ToString("ddd MMM d") + ", " + Clock(utc);
        }

        public static string Past(DateTime utc)
        {
            DateTime local = utc.ToLocalTime();
            return local.Date == DateTime.Today ? local.ToString("t") : local.ToString("ddd MMM d") + ", " + local.ToString("t");
        }

        public static string Reset(Quota quota)
        {
            if (quota.HasReset) return "It has just reset.";
            if (quota.ResetsAt == null) return quota.Name == "5-hour" ? "Not running. It starts with your next message." : "No reset time yet.";
            return "Resets in " + Span(quota.ResetsAt.Value - DateTime.UtcNow) + ", " + When(quota.ResetsAt.Value);
        }
    }

    // Colors that follow the taskbar: dark or light, or your high-contrast theme.
    sealed class Theme
    {
        public Color Surface, Border, Line, Ink, Soft, Link, FiveHour, Weekly, Low;
        public Color IconTrack, FadedInk;   // the empty part of an icon's bar, and digits that are out of date

        static readonly Theme Dark = new Theme
        {
            Surface = Hex(0x202020), Border = Hex(0x454545), Line = Hex(0x383838), Ink = Hex(0xFFFFFF), Soft = Hex(0xB4B4B4), Link = Hex(0x7CC4FF),
            FiveHour = Hex(0xD97757), Weekly = Hex(0x338CED), Low = Hex(0xF0505A), IconTrack = Hex(0x5E5E5E), FadedInk = Hex(0x8E8E8E)
        };

        static readonly Theme Light = new Theme
        {
            Surface = Hex(0xF9F9F9), Border = Hex(0xC4C4C4), Line = Hex(0xE2E2E2), Ink = Hex(0x1A1A1A), Soft = Hex(0x5C5C5C), Link = Hex(0x005FB8),
            FiveHour = Hex(0xCC6444), Weekly = Hex(0x257DE0), Low = Hex(0xD0252E), IconTrack = Hex(0xB4B8BE), FadedInk = Hex(0x868A90)
        };

        static Color Hex(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }

        public static Theme Current()
        {
            if (SystemInformation.HighContrast)
                return new Theme
                {
                    Surface = SystemColors.Window, Border = SystemColors.WindowText, Line = SystemColors.WindowText, Ink = SystemColors.WindowText,
                    Soft = SystemColors.WindowText, Link = SystemColors.HotTrack, FiveHour = SystemColors.WindowText, Weekly = SystemColors.WindowText, Low = SystemColors.WindowText,
                    IconTrack = SystemColors.GrayText, FadedInk = SystemColors.GrayText
                };
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                object light = key == null ? null : key.GetValue("SystemUsesLightTheme");
                return light is int && (int)light == 1 ? Light : Dark;
            }
        }
    }

    static class Settings
    {
        const string Key = @"Software\ClaudeQuota";

        public static bool Get(string name)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(Key))
            {
                object value = key == null ? null : key.GetValue(name);
                return value is int && (int)value != 0;
            }
        }

        public static void Set(string name, bool on)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Key)) key.SetValue(name, on ? 1 : 0, RegistryValueKind.DWord);
        }

        public static string GetText(string name)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(Key)) return (key == null ? null : key.GetValue(name) as string) ?? "";
        }

        public static void SetText(string name, string value)
        {
            if (value == GetText(name)) return;
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Key)) key.SetValue(name, value);
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point point, int flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out int x, out int y);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        // app.manifest tells Windows that this app knows Windows 10 and 11, so the version is the real one.
        public static readonly bool IsWindows11 = Environment.OSVersion.Version >= new Version(10, 0, 22000);

        // The tray is on the main screen, which always contains the point 0, 0.
        public static int DpiAt(Point point)
        {
            try
            {
                int x, y;
                return GetDpiForMonitor(MonitorFromPoint(point, 2), 0, out x, out y) == 0 ? x : 96;
            }
            catch (Exception) { return 96; }
        }

        public static void RoundCorners(IntPtr window)
        {
            int round = 2;
            try { if (IsWindows11) DwmSetWindowAttribute(window, 33, ref round, 4); }
            catch (Exception) { }
        }
    }
}
