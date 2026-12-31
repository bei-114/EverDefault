using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.ClientRace
{
    internal static class Program
    {
        private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        private static string Decode(string text) => Encoding.UTF8.GetString(Convert.FromBase64String(text));
        private static void Check(bool value, string reason)
        {
            if (!value) throw new InvalidDataException(reason);
        }

        private static void Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            Check(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
               && Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") == "bei-114/EverDefault"
               && Environment.GetEnvironmentVariable("GITHUB_REF_NAME") == "test/isolated-client-edits",
               "This fixture only runs on the isolated hosted test branch.");
            var state = Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP"), "ed-race-state");
            if (args.Single() == "worker") { Worker(); return; }
            using (var one = new Client())
            using (var two = new Client())
            {
                if (args[0] == "verify")
                {
                    var prior = RuleCodec.DeserializeObject<RuleListResult>(File.ReadAllText(state));
                    var now = one.Read();
                    Check(now.StartedUtc != prior.StartedUtc, "Expected an engine restart");
                    Check(RuleCodec.SerializeList(now.Rules) == RuleCodec.SerializeList(prior.Rules),
                        "Different rules after service restart");
                    Reject(two.Send(RuleChange.RunAll(Receipt(prior))));
                    Console.WriteLine("RACE restart persisted both winners, old service receipt rejected");
                    return;
                }
                Exercise(one, two);
                File.WriteAllText(state, RuleCodec.SerializeObject(one.Read()));
            }
        }

        // Each child has its own PipeClient and connects independently. Both children read
        // their draft before either submits. Stage both requests before releasing the writers.
        private static void Worker()
        {
            var pipe = new PipeClient();
            // Redirected stdin on a UTF-8 Windows runner can start with a BOM.
            var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, true);
            string line;
            while ((line = input.ReadLine()) != null)
            {
                IpcResponse result;
                if (line == "read") result = pipe.Send(IpcProtocol.CommandGetRules);
                else
                {
                    var change = RuleChange.Parse(Decode(line));
                    Console.WriteLine("ready");
                    if (input.ReadLine() != "go") return;
                    result = pipe.Send(IpcProtocol.CommandChangeRules, change);
                }
                Console.WriteLine(Encode(PipeJson.Serialize(result)));
            }
        }

        private sealed class Client : IDisposable
        {
            private readonly Process child = Process.Start(new ProcessStartInfo
            {
                FileName = typeof(Program).Assembly.Location, Arguments = "worker",
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true
            });

            private string Line()
            {
                var pending = child.StandardOutput.ReadLineAsync();
                Check(pending.Wait(TimeSpan.FromSeconds(15)) && pending.Result != null, "Worker unavailable");
                return pending.Result;
            }
            internal IpcResponse Result() => PipeJson.Deserialize<IpcResponse>(Decode(Line()));
            internal RuleListResult Read()
            {
                child.StandardInput.WriteLine("read");
                return RuleCodec.DeserializeObject<RuleListResult>(Accept(Result()).Payload);
            }
            internal void Stage(RuleChange input)
            {
                child.StandardInput.WriteLine(Encode(PipeJson.Serialize(input)));
                Check(Line() == "ready", "Worker not ready");
            }
            internal void Go() => child.StandardInput.WriteLine("go");
            internal IpcResponse Send(RuleChange input)
            {
                Stage(input);
                Go();
                return Result();
            }

            public void Dispose()
            {
                child.StandardInput.Close();
                Check(child.WaitForExit(10000) && child.ExitCode == 0, "Worker exit");
                child.Dispose();
            }
        }

        private static IpcResponse Accept(IpcResponse response)
        {
            Check(response.Success, response.Error ?? "Unsuccessful");
            return response;
        }

        private static void Reject(IpcResponse response)
        {
            Check(!response.Success && response.Error == RuleChange.ConflictMessage, "Expected a conflict: " + response.Error);
        }

        private static RuleChangeReceipt Receipt(RuleListResult result) =>
            new RuleChangeReceipt { StartedUtc = result.StartedUtc, RulesRevision = result.RulesRevision };

        private static RuleBase Sample(string key) =>
            new DefaultAppRule
            {
                // Use the current grouped format. A legacy ProgId with no map would
                // intentionally trigger migration on the next service startup.
                Name = key, Extensions = { ".edtest" + key },
                ProgIdMap = { { ".edtest" + key, "Example.Test." + key } },
                Mode = RuleMode.Manual, Action = RuleAction.LogOnly, Enabled = false
            };

        // The public list is sorted by priority and name, so a rename may change positions.
        private static RuleBase ById(RuleListResult list, RuleBase target) =>
            list.Rules.Single(r => r.Id == target.Id);

        private static RuleBase Rename(RuleBase rule, string name)
        {
            var edited = RuleClone.Clone(rule);
            edited.Name = name;
            return edited;
        }

        private static RuleChange Edit(RuleBase before, string name) =>
            RuleChange.Save(new[] { Rename(before, name) }, new[] { before });

        private static void Exercise(Client a, Client b)
        {
            var first = Sample("one");
            var second = Sample("two");
            Check(a.Read().Rules.Count == 0 && b.Read().Rules.Count == 0, "Expected a clean engine");
            a.Stage(RuleChange.Save(new[] { first }, null));
            b.Stage(RuleChange.Save(new[] { Rename(first, "other") }, null));
            a.Go(); b.Go();
            var ra = a.Result(); var rb = b.Result();
            Accept(ra.Success ? ra : rb);
            Reject(ra.Success ? rb : ra);
            Check(a.Read().Rules.Single().Name == (ra.Success ? first.Name : "other"), "Wrong creation winner");
            Accept(b.Send(RuleChange.Save(new[] { second }, null)));
            Console.WriteLine("RACE simultaneous same-ID create accepted 1, rejected 1");

            int winA = 0;
            var times = new List<double>();
            for (int i = 0; i < 32; ++i)
            {
                var x = a.Read(); var y = b.Read();
                Check(x.RulesRevision == y.RulesRevision && x.Rules.Count == 2, "Diverging drafts");
                var nameA = "a-" + i; var nameB = "b-" + i;
                a.Stage(Edit(ById(x, first), nameA));
                b.Stage(Edit(ById(y, first), nameB));
                var sw = Stopwatch.StartNew();
                if (i % 2 == 0) { a.Go(); b.Go(); } else { b.Go(); a.Go(); }
                ra = a.Result(); rb = b.Result();
                times.Add(sw.Elapsed.TotalMilliseconds);
                Accept(ra.Success ? ra : rb);
                Reject(ra.Success ? rb : ra);
                if (ra.Success) winA++;
                var current = b.Read();
                Check(current.Rules.Count == 2 &&
                    ById(current, first).Name == (ra.Success ? nameA : nameB) &&
                    ById(current, second).Name == second.Name, "Unexpected persisted winner");
            }
            times.Sort();
            Console.WriteLine("RACE same-rule 32 rounds, 32 accepted + 32 conflicts, winner verified 32/32. A={0} B={1} pair replies median_ms={2:F2}",
                winA, 32 - winA, (times[15] + times[16]) / 2);

            for (int i = 0; i < 12; ++i)
            {
                var x = a.Read(); var y = b.Read();
                a.Stage(Edit(ById(x, first), "left-" + i));
                b.Stage(Edit(ById(y, second), "right-" + i));
                a.Go(); b.Go();
                Accept(a.Result()); Accept(b.Result());
                var after = b.Read();
                Check(ById(after, first).Name == "left-" + i && ById(after, second).Name == "right-" + i, "Lost independent edit");
            }
            Console.WriteLine("RACE disjoint edits 12 rounds, 24/24 committed and read back");
            var stale = a.Read();
            var receipt = PipeJson.Deserialize<RuleChangeReceipt>(Accept(b.Send(Edit(ById(stale, second), "winner"))).Payload);
            var updated = b.Read();
            Reject(a.Send(RuleChange.Save(stale.Rules.Select(r => Rename(r, "stale")), stale.Rules)));
            Reject(a.Send(RuleChange.Delete(stale.Rules)));
            Reject(a.Send(RuleChange.RunSelected(stale.Rules)));
            Reject(a.Send(RuleChange.RunAll(Receipt(stale))));
            Check(RuleCodec.SerializeList(a.Read().Rules) == RuleCodec.SerializeList(updated.Rules),
                "Stale batch partially applied");
            Accept(a.Send(Edit(ById(updated, second), "after-confirmation")));
            Reject(b.Send(RuleChange.RunSaved(new[] { second.Id }, receipt)));
            var beforeDelete = b.Read();
            Accept(a.Send(RuleChange.Delete(new[] { ById(beforeDelete, first) })));
            Reject(b.Send(Edit(ById(beforeDelete, first), "resurrect")));
            Check(b.Read().Rules.Single().Id == second.Id, "Stale edit resurrected deleted rule");
            var final = Sample("final");
            var skipped = Accept(b.Send(RuleChange.Save(new[] { final }, null, run: true)));
            Check(PipeJson.Deserialize<RunNowResult>(skipped.Payload).Skipped == 1, "Disabled rule must not execute");
            var now = a.Read();
            Check(now.Rules.Count == 2 && ById(now, second).Name == "after-confirmation" &&
                ById(now, final).Name == "final", "Unexpected final state");
            Console.WriteLine("RACE stale batch save/delete, selected execution, run-all, delayed apply and resurrection all rejected");
        }
    }
}
