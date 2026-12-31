using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Ipc;

internal static class Program
{
    private static readonly PipeClient Client = new PipeClient();
    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    private static void Check(bool value, string why)
    {
        if (!value) throw new InvalidDataException(why);
    }

    private static void Main(string[] args)
    {
        Check(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
            && Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "bei-114/EverDefault"
            && Environment.GetEnvironmentVariable("GITHUB_REF_NAME") == "test/mixed-version-windows-clients",
            "Hosted test branch only");
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        var state = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP"), "ed-old-draft.json");
        using (var old = new Old())
        {
            if (args.Single() == "restart")
            {
                var draft = RuleCodec.Deserialize(File.ReadAllText(state));
                Denied(old.Send(IpcProtocol.CommandSaveRuleAndRun, draft));
                var rules = Read().Rules;
                Check(rules.Count == 2 && rules.All(r => r.Id != draft.Id && !r.Enabled), "Unexpected restart");
                Check(old.Read().Count == rules.Count, "Old reader after restart");
                Console.WriteLine("MIXED restart preserved both rules and rejected pre-deletion legacy draft");
                return;
            }
            Check(Read().Rules.Count == 0 && old.Read().Count == 0, "Expected an empty service");
            Console.WriteLine("MIXED IPC versions 2.0.4 and {0}", typeof(PipeClient).Assembly.GetName().Version);
            var original = Example("first");
            Accepted(old.Send(IpcProtocol.CommandSaveRule, original));
            var draftBeforeNewEdit = old.Read().Single();
            var modern = Read().Rules.Single();
            Accepted(Write(RuleChange.Save(new[] { Rename(modern, "modern") }, new[] { modern })));
            var stale = Rename(draftBeforeNewEdit, "old-window");
            var reply = old.Send(IpcProtocol.CommandSaveRule, stale);
            if (args[0] == "before")
            {
                Accepted(reply);
                Check(Read().Rules.Single().Name == "old-window", "Did not reproduce last-writer overwrite");
                Console.WriteLine("MIXED reproduced: unpatched host accepted the stale 2.0.4 write and lost the new edit");
                return;
            }
            Denied(reply);
            Check(Read().Rules.Single().Name == "modern", "Lost a new edit");
            Exercise(old, original.Id, state);
        }
    }

    private static DefaultAppRule Example(string key) => new DefaultAppRule
    {
        Enabled = false, Mode = RuleMode.Manual, Action = RuleAction.LogOnly,
        Name = key, Extensions = { ".edmixed" + key }, ProgIdMap = { { ".edmixed" + key, "Synthetic." + key } }
    };

    private static RuleBase Rename(RuleBase row, string name)
    {
        var copy = RuleClone.Clone(row);
        copy.Name = name;
        copy.UpdatedUtc = DateTime.UtcNow;
        return copy;
    }

    private static IpcResponse Accepted(IpcResponse r)
    {
        Check(r.Success, r.Error ?? "Request failed");
        return r;
    }

    private static void Denied(IpcResponse r) =>
        Check(!r.Success && r.Error == RuleChange.UpgradeMessage, "Expected legacy rejection, got " + r.Error);

    private static RuleListResult Read() =>
        RuleCodec.DeserializeObject<RuleListResult>(Accepted(Client.Send(IpcProtocol.CommandGetRules)).Payload);
    private static IpcResponse Write(RuleChange change) => Client.Send(IpcProtocol.CommandChangeRules, change);

    private static void Exercise(Old old, Guid id, string state)
    {
        string[] saveTypes = { IpcProtocol.CommandSaveRule, IpcProtocol.CommandSaveRules,
            IpcProtocol.CommandSaveRuleAndRun, IpcProtocol.CommandSaveRulesAndRun };
        for (int i = 0; i < 32; i++)
        {
            var legacy = old.Read().Single(r => r.Id == id);
            var current = Read().Rules.Single(r => r.Id == id);
            var candidate = Rename(current, "modern-" + i);
            var pending = RuleChange.Save(new[] { candidate }, new[] { current });
            old.Stage(saveTypes[i % 4], RuleCodec.SerializeList(new[] { Rename(legacy, "old-" + i) }));
            IpcResponse modern;
            if ((i & 1) == 0) { old.Go(); modern = Write(pending); }
            else
            {
                var task = System.Threading.Tasks.Task.Run(() => Write(pending));
                old.Go();
                modern = task.GetAwaiter().GetResult();
            }
            Denied(old.Result());
            Accepted(modern);
            Check(old.Read().Single().Name == candidate.Name, "Unconfirmed modern winner");
        }
        Console.WriteLine("MIXED same-ID 32 rounds across all four legacy save commands: 32 guarded writes retained, 32 refused");
        var prior = old.Read().Single();
        var unseen = Example("unseen");
        var before = Read();
        Denied(old.Send(IpcProtocol.CommandSaveRulesAndRun, unseen, prior));
        Denied(old.Send(IpcProtocol.CommandSaveRules, unseen, prior));
        foreach (var cmd in new[] { IpcProtocol.CommandDeleteRule, IpcProtocol.CommandDeleteRules,
            IpcProtocol.CommandRunRule, IpcProtocol.CommandRunRules, IpcProtocol.CommandRunAll })
            Denied(old.Send(cmd, prior));
        var after = Read();
        Check(after.RulesRevision == before.RulesRevision && after.Rules.Single().Name == prior.Name, "Legacy partial commit");
        Console.WriteLine("MIXED stale batches, ID-only delete/run, run-all blocked without a partial commit");
        var shared = Example("collision");
        old.Stage(IpcProtocol.CommandSaveRule, RuleCodec.SerializeList(new[] { shared }));
        old.Go();
        var newer = Write(RuleChange.Save(new[] { Rename(shared, "new-create") }, null));
        var older = old.Result();
        Check(older.Success != newer.Success, "Expected exactly one new ID");
        if (newer.Success) Denied(older);
        else Check(newer.Error == RuleChange.ConflictMessage, "Wrong new client error");
        var second = Read().Rules.Single(r => r.Id == shared.Id);
        Check(second.Name == (older.Success ? shared.Name : "new-create"), "Unexpected creation winner");
        Console.WriteLine("MIXED simultaneous same-ID creation one winner, verified");
        var saved = Accepted(old.Send(IpcProtocol.CommandSaveRulesAndRun, Example("independent")));
        Check(PipeJson.Deserialize<RunNowResult>(saved.Payload).Skipped == 1, "Disabled rule ran");
        Check(Read().Rules.Count == 3, "Old create failed");
        File.WriteAllText(state, RuleCodec.Serialize(prior));
        Accepted(Write(RuleChange.Delete(new[] { prior })));
        Denied(old.Send(IpcProtocol.CommandSaveRule, prior));
        Check(Read().Rules.All(r => r.Id != prior.Id), "Deleted rule resurrected");
        Thread.Sleep(50);
        var temp = Example("fresh");
        Accepted(old.Send(IpcProtocol.CommandSaveRules, temp));
        Accepted(Write(RuleChange.Delete(new[] { temp })));
        Console.WriteLine("MIXED legitimate legacy creates and save-and-run retained, stale resurrection rejected");
        var settings = SettingsWrite.ReadCurrent(Accepted(Client.Send(IpcProtocol.CommandGetSettings)).Payload);
        var initial = old.Settings();
        var next = PipeJson.Deserialize<AppSettings>(PipeJson.Serialize(settings));
        next.LogRetentionDays = settings.LogRetentionDays == 28 ? 29 : 28;
        Accepted(Client.Send(IpcProtocol.CommandSaveSettings, SettingsWrite.Create(next, settings)));
        old.Stage(IpcProtocol.CommandSaveSettings, initial);
        old.Go(); Denied(old.Result());
        Check(SettingsWrite.ReadCurrent(Accepted(Client.Send(IpcProtocol.CommandGetSettings)).Payload)
            .LogRetentionDays == next.LogRetentionDays, "Settings lost");
        Console.WriteLine("MIXED modern settings preserved after a stale whole-form save");
    }

    private sealed class Old : IDisposable
    {
        private readonly Process child = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("OLD_CLIENT"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        });
        private string Line()
        {
            var task = child.StandardOutput.ReadLineAsync();
            Check(task.Wait(TimeSpan.FromSeconds(15)) && task.Result != null, "Old process unavailable");
            return task.Result;
        }
        internal List<RuleBase> Read()
        {
            child.StandardInput.WriteLine(IpcProtocol.CommandGetRules);
            return RuleCodec.DeserializeList(Decode(Line()));
        }
        internal string Settings()
        {
            child.StandardInput.WriteLine(IpcProtocol.CommandGetSettings);
            return Decode(Line());
        }
        internal void Stage(string command, string value)
        {
            child.StandardInput.WriteLine(command + " " + Encode(value));
            Check(Line() == "ready", "Worker not ready");
        }
        internal void Go() => child.StandardInput.WriteLine("go");
        internal IpcResponse Result() => PipeJson.Deserialize<IpcResponse>(Decode(Line()));
        internal IpcResponse Send(string command, params RuleBase[] rules)
        {
            Stage(command, RuleCodec.SerializeList(rules));
            Go();
            return Result();
        }
        public void Dispose()
        {
            child.StandardInput.Close();
            Check(child.WaitForExit(10000) && child.ExitCode == 0, "Legacy probe exit");
            child.Dispose();
        }
    }
}
