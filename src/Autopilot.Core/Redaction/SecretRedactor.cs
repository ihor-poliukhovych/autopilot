using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Redaction;

/// <summary>
/// Masks secrets and personal or machine-specific values in free text and in error reports, so the text can leave
/// the computer (for example into an issue tracker). Pure and in-memory: no I/O, no network, no logging. The
/// original secret is never stored or echoed, only a stable placeholder such as <c>[REDACTED:token]</c>.
/// </summary>
/// <remarks>
/// Every pattern has a match timeout. If one ever fires, the whole text is replaced by
/// <see cref="Unprocessable"/> (fail closed) instead of being returned unredacted.
/// </remarks>
public static class SecretRedactor
{
    public const string Token = "[REDACTED:token]";
    public const string PrivateKey = "[REDACTED:private-key]";
    public const string Secret = "[REDACTED:secret]";
    public const string ConnectionString = "[REDACTED:connection-string]";
    public const string Credentials = "[REDACTED:credentials]";
    public const string Email = "[REDACTED:email]";
    public const string Path = "[REDACTED:path]";
    public const string Host = "[REDACTED:host]";
    public const string Ip = "[REDACTED:ip]";
    public const string Unprocessable = "[REDACTED:unprocessable]";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private const RegexOptions Opts = RegexOptions.CultureInvariant;

    private static Regex R(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, Opts | extra, Timeout);

    private const string PathStop = @"\s""'<>|*?:,;()\[\]";
    private const string HostTlds = "com|net|org|edu|gov|mil|int|local|internal|corp|lan|intranet|localdomain|home|cloud";

    /// <param name="Personal">The rule masks a path, host, e-mail or IP address, not a secret.</param>
    private sealed record Rule(Regex Regex, MatchEvaluator Evaluator, bool Personal = false);

    private static Rule Fixed(string pattern, string replacement, RegexOptions extra = RegexOptions.None) =>
        new(R(pattern, extra), m => m.Result(replacement));

    private static Rule FixedPersonal(string pattern, string replacement, RegexOptions extra = RegexOptions.None) =>
        new(R(pattern, extra), m => m.Result(replacement), Personal: true);

    private static readonly Rule[] Rules =
    [
        // Private key blocks (also when the END line is missing: everything up to the end of the text).
        Fixed(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----|\z)", PrivateKey),

        // Connection strings: a key=value;key=value list that carries a password-like key.
        new Rule(
            R(@"(?<![\w.-])(?:Server|Data Source|Host|Endpoint|DefaultEndpointsProtocol|AccountName|Provider|Driver|Initial Catalog|Database|User ID|Uid)[ \t]*=[^;\r\n""']*;(?:[^;=\r\n""']+=[^;\r\n""']*;?)+", RegexOptions.IgnoreCase),
            m => Regex.IsMatch(m.Value, @"(?:Password|Pwd|AccountKey|SharedAccessKey|SharedAccessSignature)[ \t]*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout)
                ? ConnectionString
                : m.Value),

        // URLs with user:pass@
        Fixed(@"(?<![\w.+-])([A-Za-z][A-Za-z0-9+.\-]*://)[^\s/:@]+:[^\s/@]+@", "$1" + Credentials + "@"),

        // Well-known token formats.
        Fixed(@"\bgithub_pat_[A-Za-z0-9_]{20,}", Token),
        Fixed(@"\bgh[pousr]_[A-Za-z0-9]{20,}", Token),
        Fixed(@"\b(?:AKIA|ASIA|AGPA|AIDA|AROA|ANPA)[A-Z0-9]{16}\b", Token),
        Fixed(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]*", Token),
        Fixed(@"\bxox[abprs]-[A-Za-z0-9-]{10,}", Token),
        Fixed(@"\bsk-[A-Za-z0-9_-]{20,}", Token),
        Fixed(@"\b[spr]k_(?:live|test)_[A-Za-z0-9]{10,}", Token),
        Fixed(@"\bAIza[A-Za-z0-9_-]{35}", Token),
        Fixed(@"\bnpm_[A-Za-z0-9]{36}\b", Token),
        // Azure DevOps PAT: 52 chars of base32 (lowercase a-z, 2-7), with at least one digit.
        Fixed(@"\b(?=[a-z2-7]{52}\b)(?=[a-z]*[2-7])[a-z2-7]{52}\b", Token),
        // Authorization header with any scheme (the scheme word is kept, the credential is masked).
        Fixed(@"(?<h>\bauthorization[ \t]*[:=][ \t]*(?>(?:(?:Bearer|Basic|Digest|Negotiate|NTLM|Token|ApiKey|Hawk|AWS4-HMAC-SHA256)[ \t]+)?))(?!\[REDACTED:)[^\s,;]+", "${h}" + Token, RegexOptions.IgnoreCase),
        // Bare Bearer/Basic credentials. The value must look like a token (a digit or token symbol, or 24+ chars),
        // so prose such as "basic authentication" is left alone.
        Fixed(@"\b(Bearer|Basic)[ \t]+(?=[A-Za-z0-9._~+/=-]*[0-9._~+/=-]|[A-Za-z]{24})[A-Za-z0-9._~+/=-]{8,}", "$1 " + Token, RegexOptions.IgnoreCase),

        // Local paths come before key=value so a file name such as SecretStore.cs:line 3 is not read as "secret: ...".
        // Windows user profiles first (the user name may contain a space), then any Windows / UNC / Unix path.
        FixedPersonal(@"(?<!\w)[A-Za-z]:[\\/](?:Users|Documents and Settings)[\\/](?:[^\s\\/:*?""<>|]+(?: [^\s\\/:*?""<>|]+){0,2}(?=[\\/])|[^\s\\/:*?""<>|]+)(?:[\\/][^" + PathStop + @"]*)?", Path),
        FixedPersonal(@"(?<!\w)[A-Za-z]:[\\/][^" + PathStop + @"]+", Path),
        FixedPersonal(@"(?<![\w\\])\\\\[\w.$-]+(?:\\[^" + PathStop + @"\\]+)+", Path),
        FixedPersonal(@"(?<![\w/.:\-])(?:/(?:home|Users|root|var|etc|opt|usr|tmp|mnt|srv|private|Volumes|proc|run|snap|workspace|app|build|data|github|__w)\b|~(?=/))(?:/[^" + PathStop + @"]*)?", Path),

        // key=value / key: value / JSON "key": "value" secrets.
        new Rule(
            R(@"(?<key>(?:password|passwd|pwd|passphrase|secret|token|api[_-]?key|apikey|access[_-]?key|private[_-]?key|account[_-]?key|credential)[\w.-]{0,40}(?:\\?[""'])?[ \t]*[:=][ \t]*)(?!\\?""?'?\[REDACTED:)(?<val>\\""[^""\\]{0,4000}\\""|""[^""]{0,4000}""|'[^']{0,4000}'|""[^""\r\n]*|'[^'\r\n]*|[^\s,;&""'}\]]+)", RegexOptions.IgnoreCase),
            m =>
            {
                var v = m.Groups["val"].Value;
                var quote = v.StartsWith("\\\"", StringComparison.Ordinal) ? "\\\"" : v[0] is '"' or '\'' ? v[0].ToString() : "";
                if (quote.Length > 0 && v.Length > quote.Length && !v.EndsWith(quote, StringComparison.Ordinal)) return m.Groups["key"].Value + quote + Secret;
                return m.Groups["key"].Value + quote + Secret + quote;
            }),

        // E-mail addresses.
        FixedPersonal(@"(?<![\p{L}\p{N}._%+-])[\p{L}\p{N}._%+-]+@[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", Email),

        // IP addresses and host names.
        FixedPersonal(@"\b(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}\b", Ip),
        FixedPersonal(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){1,6}:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,5})?(?![\w:])|(?<![\w:])::1(?![\w:])", Ip),
        FixedPersonal(@"(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\d.]*\d)", Ip),
        FixedPersonal(@"\b(?:DESKTOP|LAPTOP)-[A-Z0-9]{4,}\b", Host),
        // Lower-case or upper-case TLD only, so code names such as System.IO or System.Net are left alone.
        FixedPersonal(@"(?<![\w.-])(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+(?:" + HostTlds + "|" + HostTlds.ToUpperInvariant() + @")\b(?![\w-])", Host),
        // Any host name inside a URL (single-label names such as intranet servers too).
        FixedPersonal(@"(?<=://)(?!\[)[^\s/:@?#""'<>\[\]]+(?=[/:?#\s""'<>)\],;]|\z)", Host),
    ];

    /// <summary>
    /// True when the text holds a secret: a private key, a connection string with a password, a URL with credentials,
    /// a well-known token format, an authorization header or a <c>password=...</c> style pair. Paths, hosts, e-mail
    /// addresses and IP addresses do not count (a settings file holds folders and URLs on purpose). Fails closed:
    /// a pattern that times out counts as a match.
    /// </summary>
    public static bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            var result = text;
            foreach (var rule in Rules)
            {
                var next = rule.Regex.Replace(result, rule.Evaluator);
                if (!rule.Personal && !string.Equals(next, result, StringComparison.Ordinal)) return true;
                result = next;
            }

            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>Masks secrets in free text. Null-safe: null returns an empty string.</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        try
        {
            var result = text;
            foreach (var rule in Rules)
                result = rule.Regex.Replace(result, rule.Evaluator);
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return Unprocessable;
        }
    }

    /// <summary>
    /// Renders an exception (type, message, stack trace and all inner exceptions) as redacted text. Null-safe.
    /// </summary>
    public static string Redact(Exception? exception)
    {
        if (exception is null) return "";
        var sb = new StringBuilder();
        Append(sb, exception, 0);
        return sb.ToString().TrimEnd();
    }

    /// <summary>Same as <see cref="Redact(Exception?)"/>.</summary>
    public static string RedactException(Exception? exception) => Redact(exception);

    /// <summary>Redacts an error report given as text.</summary>
    public static string RedactReport(string? report) => Redact(report);

    /// <summary>Redacts an error report given as an exception.</summary>
    public static string RedactReport(Exception? exception) => Redact(exception);

    private const int MaxDepth = 16;

    private static void Append(StringBuilder sb, Exception ex, int depth)
    {
        var indent = new string(' ', Math.Min(depth, 8) * 2);
        sb.Append(indent).Append(ex.GetType().FullName).Append(": ").AppendLine(Redact(ex.Message));
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            sb.AppendLine(Redact(ex.StackTrace));

        if (depth >= MaxDepth)
        {
            sb.Append(indent).AppendLine("[inner exceptions truncated]");
            return;
        }
        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.InnerExceptions)
            {
                sb.Append(indent).AppendLine("---> inner exception:");
                Append(sb, inner, depth + 1);
            }
        }
        else if (ex.InnerException is { } single)
        {
            sb.Append(indent).AppendLine("---> inner exception:");
            Append(sb, single, depth + 1);
        }
    }
}
