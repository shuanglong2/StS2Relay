using System.Text.Json;
using StS2Relay.LiveTests;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        bool keepAlive = args.Contains("--keep", StringComparer.OrdinalIgnoreCase);
        using LiveEnvironment env = new();
        List<LiveCaseResult> results = [];
        try
        {
            Console.WriteLine("准备 Origin 双开环境.");
            env.StopAll();
            env.Prepare();
            env.StartServer();
            Console.WriteLine("Server 已监听 39000.");
            env.StartGateway();
            Console.WriteLine("Gateway 已监听 39010.");
            env.StartHost();
            Console.WriteLine("Host 已启动.");
            env.StartClient();
            Console.WriteLine("Client 已启动.");

            LiveSession session = new(env);
            LiveCases cases = new(env, session, results);
            await cases.RunAsync();
        }
        catch (Exception error)
        {
            Console.WriteLine("套件启动失败: " + error);
            results.Add(new LiveCaseResult("SUITE", "fail", error.Message));
        }
        finally
        {
            Directory.CreateDirectory(env.LogsDir);
            var report = new
            {
                generatedAt = DateTimeOffset.Now,
                pass = results.Count(item => item.Status == "pass"),
                fail = results.Count(item => item.Status == "fail"),
                skip = results.Count(item => item.Status == "skip"),
                results
            };
            File.WriteAllText(env.ReportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"结果: pass={report.pass} fail={report.fail} skip={report.skip}");
            Console.WriteLine("报告: " + env.ReportPath);
            if (!keepAlive)
            {
                env.StopAll();
            }
        }

        return results.Any(item => item.Status == "fail") ? 1 : 0;
    }
}
