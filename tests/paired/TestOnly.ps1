# Test-only additions to the pinned Next probe. Never change a production binary.
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:EVERDEFAULT_RUNNER -ne 'github-hosted') {throw 'Hosted Windows runners only'}
function Update-ProbeSource([string]$path, [string]$old, [string]$new) {
    $full = (Resolve-Path -LiteralPath $path).Path
    $inputText = [IO.File]::ReadAllText($full)
    if (!$inputText.Contains($old)) {throw "Missing fixture anchor in $path"}
    [IO.File]::WriteAllText($full, $inputText.Replace($old,$new))
}
$probe = 'Smoke/CoexistenceProbe.cs'
$client = 'Smoke/LegacyWorker.cs'
Update-ProbeSource $probe 'string subKey = @"Software\" + token;' 'string subKey = @"Software\EDNLab\" + token;'
Update-ProbeSource $probe 'Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly,' 'Action = RuleAction.Restore, OnMismatch = RuleAction.Restore,'
Update-ProbeSource $probe 'string source = Export("defaults", groups);' 'string source = Export("defaults", groups, active: true);'
Update-ProbeSource $probe 'File.Copy(Path.Combine(mixed, "rules.json"), Path.Combine(folder, "rules.json"), overwrite: true);' 'foreach (var file in files) File.Copy(Path.Combine(mixed, file), Path.Combine(folder, file), overwrite: true);'
Update-ProbeSource $client 'bool active = repairs > 0;' @'
        bool watchOnly = !sandbox && rules.Count == 6 && rules.All(r => r is DefaultAppRule { Action: RuleAction.LogOnly, ManageOpenWith: false, ManageFileAssociation: false });
        bool active = repairs > 0;
'@
Update-ProbeSource $client 'rules.Count, active,' 'rules.Count, active || watchOnly,'
Update-ProbeSource $client 'execution={active}.' 'monitoring={active || watchOnly}, stock defaults read-only={watchOnly}.'
Update-ProbeSource $probe 'key.SetValue("Theme", "light");' 'key.SetValue("Theme", "light"); key.SetValue("Neighbour", "sentinel");'
Update-ProbeSource $probe 'var idle = Wait(' @'
                void Arm()
                {
                    var armed = Call(new(WorkerAction.Protect, Read().Revision, version, RuleId: preference.Id));
                    Require(armed.Protection is { Armed.Length: 1 } && armed.Protection.Armed.Single() == preference.Id &&
                        armed.Watchers == 1 && armed.ExcludedDefaults == 6, "Invalid grant scope.");
                }
                void TriggerAndCheck(string label)
                {
                    var before = Read();
                    var count = before.Recent.Count(r => r.Repaired);
                    key.SetValue("Theme", "dark");
                    var done = Wait(s => s.Recent.Count(r => r.Repaired) > count, label);
                    Thread.Sleep(400);
                    done = Read();
                    Require(done.Recent.Count(r => r.Repaired) == count + 1 && done.Recent.All(r => r.RuleId == preference.Id && r.Success) &&
                        done.Protection is { Armed.Length: 1, Pending: 1 } && done.ExcludedDefaults == 6 && done.Watchers == 1 &&
                        done.ObservationId == before.ObservationId && (string?)key.GetValue("Theme") == "light" &&
                        (string?)key.GetValue("Neighbour") == "sentinel", "Unexpected repair, missing journal or changed neighbour.");
                    Console.WriteLine($"PAIR {label}: Next repaired its one preference once; 6 excluded; adjacent value unchanged.");
                }
                var idle = Wait(
'@
Update-ProbeSource $probe '}, sandbox: true, repairs: 76);' @'
                    Arm();
                    fixture.Round(3, () => TriggerAndCheck("parallel fixture"));
                    VerifyFiles(source);
                }, sandbox: true, repairs: 114);
                LegacyWorker.Exercise(legacy, groups, () =>
                {
                    TriggerAndCheck("stock monitoring");
                    VerifyFiles(source);
                });
'@
Update-ProbeSource $probe 'VerifyFiles(mixed);' @'
                    Require((string?)key.GetValue("Theme") == "light" && Read().Protection is { Armed.Length: 0 }, "Grant not released.");
                    VerifyFiles(mixed);
'@
Update-ProbeSource $probe 'VerifySplit(Wait(s => s.Recent.Count > 0, "re-arm"));' @'
                // The history intentionally retains our two earlier repairs. Use a new
                // signal and compare the count instead of requiring an empty history.
                var reactivated = Read();
                int repairsBefore = reactivated.Recent.Count(r => r.Repaired);
                Require(reactivated.Protection is { Armed.Length: 0 } && reactivated.Version == version &&
                    reactivated.SplitDefaults && reactivated.ExcludedDefaults == 6 && reactivated.Watchers == 1 &&
                    reactivated.Monitored == 1 && reactivated.Fallback == 0 && !reactivated.ScopeBlocked,
                    "Unexpected scope on reactivation.");
                key.SetValue("Theme", "dark");
                var afterSignal = Wait(s => s.Checks > reactivated.Checks && s.Recent.FirstOrDefault()?.Matches == false, "re-arm");
                Require(afterSignal.Recent.All(r => r.RuleId == preference.Id && r.Success) &&
                    afterSignal.Recent.Count(r => r.Repaired) == repairsBefore && afterSignal.Protection is { Armed.Length: 0 } &&
                    (string?)key.GetValue("Theme") == "dark", "Old grant came back after reactivation.");
                key.SetValue("Theme", "light");
                Console.WriteLine("PAIR overlap: scope blocked, 0 watchers and grants; restart did not reinstate grant.");
'@
