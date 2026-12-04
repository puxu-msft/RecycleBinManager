using System.Text;

namespace RecycleBinManager.Server.Services;

public static class SupervisorExitCodes
{
    public const int Normal = 0;
    public const int ElevateRestart = 42;
}

public sealed record CliOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int? RequestedPort { get; init; }
    public bool NoOpen { get; init; }
    public bool StartElevated { get; init; }
    public bool RunAsWorker { get; init; }
    public bool IsSupervised { get; init; }
    public string? ControlToken { get; init; }
    public string ElevationResult { get; init; } = "none"; // none | elevated | cancelled | failed
    public string? ElevationMessage { get; init; }

    public int EffectivePort => RequestedPort ?? 5178;

    public static CliOptions Parse(string[] args)
    {
        string host = "127.0.0.1";
        int? requestedPort = null;
        bool noOpen = false;
        bool startElevated = false;
        bool runAsWorker = false;
        bool isSupervised = false;
        string? controlToken = null;
        string elevationResult = "none";
        string? elevationMessage = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if ((arg == "--port" || arg == "-p") && i + 1 < args.Length &&
                int.TryParse(args[i + 1], out var p) && p is > 0 and <= 65535)
            {
                requestedPort = p;
                i++;
            }
            else if (arg.StartsWith("--port=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg[7..], out var pe) && pe is > 0 and <= 65535)
            {
                requestedPort = pe;
            }
            else if (arg == "--host" && i + 1 < args.Length)
            {
                host = args[++i];
            }
            else if (arg.StartsWith("--host=", StringComparison.OrdinalIgnoreCase))
            {
                host = arg[7..];
            }
            else if (arg == "--no-open")
            {
                noOpen = true;
            }
            else if (arg == "--elevate")
            {
                startElevated = true;
            }
            else if (arg == "--worker" || arg == "--no-wrapper")
            {
                runAsWorker = true;
            }
            else if (arg == "--supervised")
            {
                isSupervised = true;
            }
            else if (arg == "--control-token" && i + 1 < args.Length)
            {
                controlToken = args[++i];
            }
            else if (arg.StartsWith("--control-token=", StringComparison.OrdinalIgnoreCase))
            {
                controlToken = arg["--control-token=".Length..];
            }
            else if (arg == "--elevation-result" && i + 1 < args.Length)
            {
                elevationResult = NormalizeOutcome(args[++i]);
            }
            else if (arg.StartsWith("--elevation-result=", StringComparison.OrdinalIgnoreCase))
            {
                elevationResult = NormalizeOutcome(arg["--elevation-result=".Length..]);
            }
            else if (arg == "--elevation-message-b64" && i + 1 < args.Length)
            {
                elevationMessage = DecodeBase64Url(args[++i]);
            }
            else if (arg.StartsWith("--elevation-message-b64=", StringComparison.OrdinalIgnoreCase))
            {
                elevationMessage = DecodeBase64Url(arg["--elevation-message-b64=".Length..]);
            }
        }

        return new CliOptions
        {
            Host = host,
            RequestedPort = requestedPort,
            NoOpen = noOpen,
            StartElevated = startElevated,
            RunAsWorker = runAsWorker,
            IsSupervised = isSupervised,
            ControlToken = controlToken,
            ElevationResult = elevationResult,
            ElevationMessage = elevationMessage
        };
    }

    public static string NormalizeOutcome(string? raw)
    {
        return raw?.Trim().ToLowerInvariant() switch
        {
            "elevated" => "elevated",
            "cancelled" => "cancelled",
            "failed" => "failed",
            _ => "none"
        };
    }

    public static string EncodeBase64Url(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static string? DecodeBase64Url(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
            return null;
        try
        {
            var padded = encoded.Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod > 0)
                padded += new string('=', 4 - mod);
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch
        {
            return null;
        }
    }
}

public static class CommandLineBuilder
{
    /// <summary>
    /// Quotes a single argument according to Windows CreateProcess / CommandLineToArgvW rules
    /// so it is safe when passed via ProcessStartInfo.Arguments with UseShellExecute = true.
    /// </summary>
    public static string QuoteArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        bool needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"');
        if (!needsQuotes)
            return arg;

        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;

        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    public static string JoinArguments(IEnumerable<string> args)
    {
        return string.Join(' ', args.Select(QuoteArgument));
    }
}
