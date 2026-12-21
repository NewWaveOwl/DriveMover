using System.Text.RegularExpressions;

namespace DriveMover.Infrastructure;

public static partial class DiagnosticRedactor
{
    [GeneratedRegex(@"(?i)(authorization\s*[:=]\s*(?:bearer\s+)?|(?:access_token|refresh_token|client_secret|password|token)\s*[""']?\s*[:=]\s*[""']?)[^\s&,;""']+|https?://[^\s""']+")]
    private static partial Regex Sensitive();

    public static string Redact(string message) => Sensitive().Replace(message, "[redacted]");
}
