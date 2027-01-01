using System.Text;
using System.Text.Json;
using Greenline.Engine;

// The VS Code extension talks to this process with one JSON object per line:
//   stdin  : commands  (init, changed, runAll, runTests, setAutoRun, shutdown)
//   stdout : events    (status, log, state, runStarted, buildFailed, cycleCancelled...)
//   stderr : free-form diagnostics (shown in the "Greenline" output channel)

var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
var protocol = new Protocol(Console.OpenStandardOutput());
Log.Initialize(Console.OpenStandardError());

GreenlineEngine? engine = null;
EngineOptions? options = null; // kept when the engine can't start, so that "clean" can repair it
Log.Write($"Greenline engine {typeof(GreenlineEngine).Assembly.GetName().Version} on .NET {Environment.Version}");

while (true)
{
    var line = await stdin.ReadLineAsync();
    if (line is null) break; // extension closed the pipe

    if (string.IsNullOrWhiteSpace(line)) continue;

    JsonDocument document;
    try
    {
        document = JsonDocument.Parse(line);
    }
    catch (JsonException ex)
    {
        Log.Write($"Invalid message: {ex.Message}");
        continue;
    }

    using (document)
    {
        var root = document.RootElement;
        var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
        try
        {
            switch (type)
            {
                case "init":
                    engine?.Dispose();
                    engine = null;
                    options = EngineOptions.FromJson(root);
                    engine = new GreenlineEngine(options, protocol);
                    engine.Start();
                    break;
                case "clean":
                    if (options != null)
                    {
                        var force = root.TryGetProperty("force", out var forced) && forced.ValueKind == JsonValueKind.True;
                        engine?.Dispose();
                        engine = null;
                        GreenlineEngine.CleanShadowCopy(options, force);
                        protocol.Log("Shadow copy deleted, starting from scratch.");
                        engine = new GreenlineEngine(options, protocol);
                        engine.Start();
                    }
                    break;
                case "changed":
                    engine?.NotifyChanged();
                    break;
                case "runAll":
                    engine?.RunAll();
                    break;
                case "runTests":
                    if (root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
                    {
                        engine?.RunTests(ids.EnumerateArray().Select(i => i.GetString()).OfType<string>().ToList());
                    }
                    break;
                case "setAutoRun":
                    engine?.SetAutoRun(root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.True);
                    break;
                case "shutdown":
                    engine?.Dispose();
                    return;
                default:
                    Log.Write($"Unknown message type '{type}'");
                    break;
            }
        }
        catch (ShadowRootException ex)
        {
            Log.Write(ex.Message);
            protocol.Status("error", ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            Log.Write($"Error handling '{type}': {ex}");
            protocol.Status("error", ex.Message);
        }
    }
}

engine?.Dispose();
