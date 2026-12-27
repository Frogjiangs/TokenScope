using System.Text.Json;
using System.Text.Json.Serialization;
using TokenScope.Core.Analytics.Joint;

// Offline-only: --joint-json [one case.json], or one request per line on stdin.
internal static class JointJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal static int Run(string[] args)
    {
        if (args.Length == 2) Output(File.ReadAllText(args[1]));
        else while (Console.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) Output(line);
        return 0;
    }

    private static void Output(string json)
    {
        using var document = JsonDocument.Parse(json);
        var input = document.RootElement;
        if (input.TryGetProperty("Objective", out var objective))
        {
            var a = input.GetProperty("A").Deserialize<double[][]>(Options)!;
            var b = input.GetProperty("B").Deserialize<double[]>(Options)!;
            var rows = a.Select((coefficients, i) => LinearRow.Dense(coefficients, b[i])).ToArray();
            var result = Simplex.Maximize(rows, objective.Deserialize<double[]>(Options)!);
            Print(new { Status = result.Status.ToString(), result.Value, X = result.Proof.Origin.Select(Parse), result.Proof });
            return;
        }
        var evidence = input.TryGetProperty("Evidence", out var e) ? e.Deserialize<JointChangeEvidence>(Options) : null;
        if (input.TryGetProperty("Before", out var before))
        {
            Print(JointEstimator.Diagnose(Window(before), Window(input.GetProperty("After")), evidence));
            return;
        }
        var windows = input.TryGetProperty("Windows", out var set)
            ? set.Deserialize<JointWindow[]>(Options)!
            : [Window(input.TryGetProperty("Window", out var data) ? data : input)];
        if (input.TryGetProperty("Cut", out var cut))
        {
            Print(JointEstimator.Diagnose(windows.Single(), cut.GetDateTimeOffset(), evidence));
            return;
        }
        if (input.TryGetProperty("RatioBounds", out _)) throw new ArgumentException("Pass complete Windows for joint estimation.");
        var normalization = input.TryGetProperty("Normalization", out var h)
            ? h.Deserialize<Dictionary<string, double>>(Options) : null;
        var fit = JointEstimator.Solve(windows, normalization);
        var output = JsonSerializer.SerializeToNode(fit, Options)!;
        if (fit.IsFeasible && input.TryGetProperty("Composition", out var composition))
        {
            var vector = composition.Deserialize<Dictionary<string, double>>(Options)!;
            var reciprocal = input.TryGetProperty("Reciprocal", out var inverse) && inverse.GetBoolean();
            var multiplier = input.TryGetProperty("Multiplier", out var scale) ? scale.GetDouble() : 1;
            output["Combination"] = JsonSerializer.SerializeToNode(fit.Combination(vector), Options);
            output["Target"] = JsonSerializer.SerializeToNode(fit.Project(vector, reciprocal, multiplier), Options);
            output["CardTarget"] = JsonSerializer.SerializeToNode(fit.CardProject(vector, reciprocal, multiplier), Options);
        }
        Print(output);
    }

    private static JointWindow Window(JsonElement input) => input.Deserialize<JointWindow>(Options)!;
    private static double Parse(string s)
    {
        var parts = s.Split('/');
        return double.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) /
            (parts.Length == 1 ? 1 : double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }
    private static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Options));
}
