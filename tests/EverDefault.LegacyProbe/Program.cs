using System;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Ipc;

// Compiled against the original e184689 (2.0.4) IPC, serialization and model assemblies.
internal static class Program
{
    private static void Main()
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("GITHUB_REF_NAME") != "test/mixed-version-windows-clients" ||
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "bei-114/EverDefault")
            throw new InvalidOperationException("Hosted test branch only");
        if (typeof(PipeClient).Assembly.GetName().Version.ToString(3) != "2.0.4")
            throw new InvalidOperationException("Wrong legacy assembly");
        Console.OutputEncoding = new UTF8Encoding(false);
        var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, true);
        var pipe = new PipeClient();
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            var command = line.Split(' ')[0];
            object payload = null;
            if (command == IpcProtocol.CommandGetRules)
            {
                var data = pipe.Send(command);
                if (!data.Success) throw new InvalidDataException(data.Error);
                var result = RuleCodec.DeserializeObject<RuleListResult>(data.Payload);
                Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(RuleCodec.SerializeList(result.Rules))));
                continue;
            }
            if (command == IpcProtocol.CommandGetSettings)
            {
                var data = pipe.Send(command);
                if (!data.Success) throw new InvalidDataException(data.Error);
                Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    PipeJson.Serialize(PipeJson.Deserialize<AppSettings>(data.Payload)))));
                continue;
            }
            string input = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(command.Length + 1)));
            if (command == IpcProtocol.CommandSaveSettings)
                payload = PipeJson.Deserialize<AppSettings>(input);
            else
            {
                var rules = RuleCodec.DeserializeList(input);
                switch (command)
                {
                    case IpcProtocol.CommandSaveRule:
                    case IpcProtocol.CommandSaveRuleAndRun:
                        payload = RuleCodec.Serialize(rules.Single()); break;
                    case IpcProtocol.CommandSaveRules:
                    case IpcProtocol.CommandSaveRulesAndRun:
                        payload = rules.Select(RuleCodec.Serialize).ToList(); break;
                    case IpcProtocol.CommandDeleteRule:
                    case IpcProtocol.CommandRunRule:
                        payload = rules.Single().Id.ToString(); break;
                    case IpcProtocol.CommandDeleteRules:
                    case IpcProtocol.CommandRunRules:
                        payload = rules.Select(r => r.Id.ToString()).ToList(); break;
                    case IpcProtocol.CommandRunAll:
                        break;
                    default: throw new InvalidDataException("Invalid fixture command");
                }
            }
            Console.WriteLine("ready");
            if (reader.ReadLine() != "go") return;
            var reply = pipe.Send(command, payload);
            Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(PipeJson.Serialize(reply))));
        }
    }
}
