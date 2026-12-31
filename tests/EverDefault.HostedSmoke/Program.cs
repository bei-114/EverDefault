using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Persistence;
using Microsoft.Win32;

namespace EverDefault.HostedSmoke
{
    // Only on a fresh GitHub-hosted Windows VM. No existing extension, profile,
    // command, executable association or protected preference is changed.
    internal static class Program
    {
        const string FileRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\";
        const string UrlRoot = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\";
        const string Classes = @"Software\Classes\";
        const string Expected = "EDSample.Original";
        static readonly PipeClient Pipe = new PipeClient();
        static readonly string Here = AppDomain.CurrentDomain.BaseDirectory;
        static string Tag, Label;
        static string Extension(int n) => ".edsmoke" + Tag + "x" + n;
        static string Protocol(int n) => "edsmoke" + Tag + "p" + n;
        static string Sid => WindowsIdentity.GetCurrent().User.Value;
        static void Require(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
        static int Main(string[] args)
        {
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                Require(args.Length >= 2 && Guid.TryParseExact(args[1], "N", out _), "Invalid test id");
                Tag = args[1];
                var peer = args[0] == "peer";
                Require(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
                        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
                        Environment.GetEnvironmentVariable("ED_HOSTED_SERVICE_CHECK") == Tag, "Hosted VM only");
                Require(!WindowsIdentity.GetCurrent().IsSystem, "Client must not be SYSTEM");
                if (args[0] == "primary")
                {
                    Require(Environment.UserName == "ep" + Tag.Substring(0,10), "Unexpected primary identity");
                    Seed();
                    using (File.OpenRead(Path.Combine(Here, "primary.ready")))
                    {
                        foreach (var label in new[] { "fixed", "fast" })
                        {
                            WaitFor(() => File.Exists(Path.Combine(Here, label + ".start")),180000);
                            Label = label;
                            Run(args[2]);
                            using (File.OpenRead(Path.Combine(Here, label + ".complete")))
                                WaitFor(() => File.Exists(Path.Combine(Here, label + ".next")),30000);
                        }
                        WaitFor(() => File.Exists(Path.Combine(Here, "exit")),60000);
                    }
                    return 0;
                }
                if (peer)
                {
                    Require(Environment.UserName == "ed" + Tag.Substring(0,10), "Unexpected secondary identity");
                    Seed();
                    using (File.OpenRead(Path.Combine(Here, "ready")))
                    {
                        foreach (var label in new[] { "fixed", "fast" })
                        {
                            WaitFor(() => File.Exists(Path.Combine(Here, label + ".go")), 180000);
                            using (var key = Registry.CurrentUser.OpenSubKey(Classes + Extension(0), true))
                            {
                                Require((string)key.GetValue("") == Expected, "Other client changed peer data");
                                key.SetValue("", "EDSample.Peer." + label);
                                WaitFor(() => File.Exists(Path.Combine(Here, label + ".seen")), 30000);
                                Require((string)key.GetValue("") == "EDSample.Peer." + label, "Peer data was rewritten");
                                key.SetValue("", Expected);
                            }
                            using (File.OpenRead(Path.Combine(Here, label + ".done")))
                                WaitFor(() => File.Exists(Path.Combine(Here, label + ".release")), 30000);
                        }
                        WaitFor(() => File.Exists(Path.Combine(Here, "exit")), 60000);
                    }
                    return 0;
                }
                if (args[0] == "seed")
                {
                    Require(!Directory.Exists(DataPaths.Root), "Existing application data");
                    if (args[2] == "runner") Seed();
                    var rules = new List<RuleBase>();
                    for (var i = 0; i < 6; i++)
                    {
                        var app = new DefaultAppRule
                        {
                            Name = "Fixture " + i, AppName = "Fixture " + i, Action = RuleAction.LogOnly,
                            Mode = RuleMode.Monitor, ManageOpenWith = false, ManageFileAssociation = true
                        };
                        if (i == 5)
                        {
                            app.Protocols = Enumerable.Range(0, 3).Select(Protocol).ToList();
                            app.ProtocolProgId = Expected;
                        }
                        else
                        {
                            app.Extensions = Enumerable.Range(i * 7, 7).Select(Extension).ToList();
                            app.ProgId = Expected;
                        }
                        rules.Add(app);
                    }
                    new JsonSettingsStore().Save(new AppSettings { TargetUserScope = UserScopeMode.AllUsers });
                    new JsonRuleStore().ReplaceAll(rules);
                    var loaded = new JsonRuleStore().GetAll();
                    Require(loaded.Count == 6 && loaded.All(r => r is DefaultAppRule && r.Action == RuleAction.LogOnly), "Fixture must remain read-only");
                    Console.WriteLine("SMOKE seeded 6 observation groups, 35 extensions and 3 protocols");
                }
                else if (args[0] == "run")
                {
                    Label = args[2];
                    Run(args[3]);
                }
                else throw new Exception("Invalid mode");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SMOKE failure " + ex.GetType().Name + " " + ex.Message);
                if (args.Length > 0 && args[0] == "peer") return ex.Message == "Hosted VM only" ? 25 : 26;
                return 1;
            }
        }
        static void Seed()
        {
            foreach (var i in Enumerable.Range(0,35))
            {
                Create(FileRoot + Extension(i), "Marker", "unchanged");
                Create(Classes + Extension(i), "", Expected);
            }
            foreach (var i in Enumerable.Range(0,3)) Create(UrlRoot + Protocol(i), "Marker", "unchanged");
        }
        static void Create(string path, string name, string data)
        {
            using (var check = Registry.CurrentUser.OpenSubKey(path)) Require(check == null, "Synthetic target already exists");
            using (var key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue(name, data);
        }
        static void WaitFor(Func<bool> test, int timeout = 6000)
        {
            var sw = Stopwatch.StartNew();
            while (!test())
            {
                if (sw.ElapsedMilliseconds >= timeout) throw new TimeoutException("Timed out waiting for isolated fixture");
                Thread.Sleep(8);
            }
        }
        static ServiceStatus Status() => Pipe.Send<ServiceStatus>(IpcProtocol.CommandGetStatus);
        static List<ChangeLogEntry> NewRows(long after) =>
            Pipe.Send<LogPage>(IpcProtocol.CommandGetLog, new LogQuery { AfterId = after, Max = 100 }).Entries;
        static void Mark(string part) => File.WriteAllText(Path.Combine(Here, Label + "." + part), "");
        static bool Locked(string part)
        {
            try { using (File.Open(Path.Combine(Here, Label + "." + part),FileMode.Open, FileAccess.Read, FileShare.None)) return false; }
            catch (IOException) { return true; }
        }
        static void Run(string peerSid)
        {
            var status = Status();
            Require(status.HostMode == ServiceHostMode.Service && status.Running && status.RuleCount == 6, "SCM startup or rule count");
            Require(peerSid != Sid && peerSid.StartsWith("S-1-5-21-"), "Peer must be a different test profile");
            Console.WriteLine("SMOKE {0} active={1} rules={2} service-mode=yes", Label, status.ActiveWatchers, status.RuleCount);
            Require(status.ActiveWatchers == 146, "Expected 73 exact keys per profile");
            Thread.Sleep(900);
            using (var warm = Registry.CurrentUser.OpenSubKey(FileRoot + Extension(2), true))
            {
                var before = Status();
                warm.SetValue("Marker", Label);
                WaitFor(() => Status().LastAssociationSignalUtc != before.LastAssociationSignalUtc);
                Thread.Sleep(650);
                Require(Status().LogLastId == before.LogLastId, "Unrelated marker must not count as a mismatch");
            }
            var times = new List<double>();
            for (int i=0; i<11; i++)
            {
                var index = i == 10 ? 34 : (i % 5) * 7 + i / 5;
                var path = Classes + Extension(index);
                using (var key = Registry.CurrentUser.OpenSubKey(path, true))
                {
                    var before = Status();
                    var stamp = DateTime.UtcNow;
                    var sw = Stopwatch.StartNew();
                    var last = 0;
                    for (var j=0; j<(i==10?20:1);j++) { key.SetValue("", "EDSample.Other." + j); last = j; }
                    WaitFor(() => Status().LogLastId > before.LogLastId);
                    var rows = NewRows(before.LogLastId);
                    var ms = sw.Elapsed.TotalMilliseconds;
                    var end = Status();
                    Require(rows.Count == 1 && rows[0].KeyPath == @"HKEY_USERS\" + Sid + "\\" + path &&
                            rows[0].Origin == ChangeOrigin.Watcher && rows[0].Result == "logged"
                            && rows[0].OldData == "EDSample.Other." + last, "Single-account observation must target only the changed preference");
                    Require((string)key.GetValue("") == "EDSample.Other." + last && rows[0].NewData == null, "Read-only check rewrote data");
                    Require(end.LastAssociationSignalUtc.HasValue && end.LastAssociationSignalUtc != before.LastAssociationSignalUtc, "No signal reported");
                    Console.WriteLine("SMOKE {0} {1} signalWall={2:F3} logWall={3:F3} ipcTotal={4:F3} ms", Label, i==10?"burst20":"single",
                        (end.LastAssociationSignalUtc.Value-stamp).TotalMilliseconds, (rows[0].Utc-stamp).TotalMilliseconds, ms);
                    if(i<10) times.Add(ms);
                    key.SetValue("", Expected);
                    Thread.Sleep(650);
                    Require(Status().LogLastId == end.LogLastId, "No echo expected after resetting fixture");
                }
            }
            times.Sort();
            Console.WriteLine("SMOKE {0} median={1:F3} min={2:F3} max={3:F3} ms n=10",Label,(times[4]+times[5])/2,times.First(),times.Last());
            var prior = Status();
            Mark("go");
            WaitFor(() => Status().LogLastId > prior.LogLastId);
            var changes = NewRows(prior.LogLastId);
            Require(changes.Count==1 && changes[0].KeyPath == @"HKEY_USERS\" + peerSid + "\\" + Classes + Extension(0)
                && changes[0].OldData == "EDSample.Peer." + Label && changes[0].Result=="logged", "Second profile was not isolated");
            using (var own = Registry.CurrentUser.OpenSubKey(Classes + Extension(0)))
                Require((string)own.GetValue("") == Expected, "Peer must not change first profile");
            Mark("seen");
            WaitFor(() => Locked("done"));
            Mark("release");
            Thread.Sleep(650);
            Console.WriteLine("SMOKE {0} independent secondary account verified",Label);

            // Synthetic protocol roots have no application selection. Verify a
            // signal is observable without setting any OS-protected association.
            var lastStatus = Status();
            using (var key = Registry.CurrentUser.OpenSubKey(UrlRoot + Protocol(0),true)) key.SetValue("Marker", Label);
            WaitFor(() => Status().LastAssociationSignalUtc != lastStatus.LastAssociationSignalUtc);
            Thread.Sleep(850);
            var reports = NewRows(lastStatus.LogLastId);
            Require(reports.Count==1 && reports[0].KeyPath.StartsWith(@"HKEY_USERS\" + Sid + "\\" + UrlRoot + Protocol(0) + "\\", StringComparison.OrdinalIgnoreCase)
                    && reports.All(row => row.Result=="logged" && row.NewData == null), "Only the signalled test protocol in the correct account may be reported");
            Require(Status().FailedCount==0 && Status().BlockedCount==0, "Unexpected write or failure");
            Console.WriteLine("SMOKE {0} protocol marker noticed, declarations unavailable={1}, blocked=0 failed=0",Label,reports.Count);
        }
    }
}
