using System.Text.RegularExpressions;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The text of a pull request (title, body or description, review summary, line comment) is refused because it holds a secret.
/// The message names the part and the kind of secret, never the value, and says what to do.
/// </summary>
public sealed class PublishedTextRefusedException(string message) : Exception(message);

/// <summary>
/// The check of the text that leaves for a pull request (ADR 0325). It runs where the publishers (GitHub, Azure DevOps), the pull
/// request connectors and the Azure DevOps client hand the text over, so the task text, the agent's summary, doubts and reviewer
/// notes, the review comment posted from the site and <c>ado pr create</c> all pass it. The text is never changed: it is published
/// byte for byte, or refused with a reason before anything is pushed or posted.
/// </summary>
/// <remarks>
/// Not covered: other text that code sends to <c>gh</c> (the knowledge base pull request, the integration pull request and the
/// replies to pull request feedback). It is built from ids, branch names and fixed wording, not from the agent's text.
/// A narrower rule than <see cref="Redaction.SecretRedactor"/>, which also masks paths and any <c>token: value</c> pair. A finding
/// has the form <c>src/Auth/TokenService.cs:42: text</c>, and prose says <c>cancellationToken: ct</c>; neither is a secret. Only a
/// token of a known form, a private key block, a URL with user:pass@ and a key such as <c>password</c> followed by a value that looks
/// like a secret (8+ characters with a letter and a digit or symbol, no file name) count. Markdown marks and closing punctuation
/// around the value are not part of it. A placeholder such as <c>[REDACTED:token]</c> is not a secret. A pattern that times out
/// refuses the text (fail closed). A value that starts with <c>$</c>, <c>%</c> or <c>(</c> is read as a variable or an expression and passes.
/// </remarks>
public static class PublishedText
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private static Regex R(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, RegexOptions.CultureInvariant | extra, Timeout);

    private sealed record Form(string What, Regex Regex);

    private static readonly Form[] Forms =
    [
        new("a private key", R(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----")),
        // The user name may be empty (redis://:password@host).
        new("a URL with a user name and password", R(@"(?<![\w.+-])[A-Za-z][A-Za-z0-9+.\-]*://(?!\[REDACTED)[^\s/:@]*:(?!\[REDACTED)[^\s/@]+@")),
        new("a GitHub token", R(@"\bgithub_pat_[A-Za-z0-9_]{20,}")),
        new("a GitHub token", R(@"\bgh[pousr]_[A-Za-z0-9]{20,}")),
        new("an AWS access key", R(@"\b(?:AKIA|ASIA|AGPA|AIDA|AROA|ANPA)[A-Z0-9]{16}\b")),
        new("a JSON web token", R(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]*")),
        new("a Slack token", R(@"\bxox[abprs]-[A-Za-z0-9-]{10,}")),
        new("an API key", R(@"\bsk-[A-Za-z0-9_-]{20,}")),
        new("an API key", R(@"\b[spr]k_(?:live|test)_[A-Za-z0-9]{10,}")),
        new("a Google API key", R(@"\bAIza[A-Za-z0-9_-]{35}")),
        new("an npm token", R(@"\bnpm_[A-Za-z0-9]{36}\b")),
        // Azure DevOps personal access token: 52 characters of base32 (a-z, 2-7) with at least one digit.
        new("an Azure DevOps token", R(@"\b(?=[a-z2-7]{52}\b)(?=[a-z]*[2-7])[a-z2-7]{52}\b")),
    ];

    // "Authorization: <value>": the value counts when it has a scheme word (Bearer, Basic, ...) or a digit, and is not a file or a path.
    // "Authorization: src/Api/AuthPolicies.cs:12" and "Authorization: RequireAuthorization()" are prose.
    private static readonly Regex AuthorizationHeader = R(
        @"\bauthorization[ \t]*[:=][ \t]*(?:(?<scheme>Bearer|Basic|Digest|Negotiate|NTLM|Token|ApiKey)[ \t]+)?(?!\[REDACTED:)(?<val>[A-Za-z0-9._~+/=-]{16,})",
        RegexOptions.IgnoreCase);

    // Case-sensitive on purpose: the lower-case words "basic" and "bearer" are prose. A file name or path after the word is not a credential.
    private static readonly Regex BearerCredential = R(@"\b(?:Bearer|Basic)[ \t]+(?<val>(?=[A-Za-z0-9._~+/=-]*[0-9._~+/=-]|[A-Za-z]{24})[A-Za-z0-9._~+/=-]{16,})");

    // The key sits right before the colon or equals sign, so "TokenService.cs:42:" and "PasswordHasher.cs:12" are not pairs. Markdown
    // marks around the key or after the colon (**Password:** x, `password`: x) and a quote are skipped. The key is not the end of
    // "PublicKeyToken", the name of a .NET assembly part whose value is a public identifier.
    private static readonly Regex Pair = R(
        @"(?<!public[_-]?key)(?:password|passwd|pwd|passphrase|secret|token|api[_-]?key|access[_-]?key|private[_-]?key|account[_-]?key|shared[_-]?access[_-]?key|client[_-]?secret|credential)s?(?:\\?[""'*`]){0,4}[ \t]*[:=][ \t]*[*`]{0,3}[ \t]*(?<val>""[^""\r\n]{0,200}""|'[^'\r\n]{0,200}'|[^\s,;&""'}\]]+)",
        RegexOptions.IgnoreCase);

    // A name of a file the text points to. Only known extensions: a value such as "Hunter2.hunter" is a password, not a file.
    private static readonly Regex FileName = R(
        @"^[\w./\\-]+\.(?:cs|csx|csproj|sln|slnx|props|targets|json|jsonl|md|txt|yml|yaml|xml|html?|css|scss|js|jsx|mjs|ts|tsx|py|rb|go|rs|java|kt|c|h|cpp|hpp|sh|ps1|bat|cmd|sql|toml|ini|cfg|conf|config|lock|log|razor|cshtml|resx|svg|png|jpe?g|gif|zip|dll|exe|pem|env)(?::\d+)*$",
        RegexOptions.IgnoreCase);

    // The name of a hash or cipher, as in "password: SHA256-hashed" or "token: HMAC-SHA256": prose about how a password is kept.
    private static readonly Regex AlgorithmName = R(@"^(?:sha|md|aes|rsa|hmac|pbkdf|bcrypt|argon|scrypt|crc)[-_]?\d*(?:[-_][A-Za-z0-9]+)*$", RegexOptions.IgnoreCase);

    private static readonly Regex PathLike = R(@"^[\w.-]*(?:/[\w.-]+)+/?$");

    /// <summary>The reason to refuse <paramref name="text"/>, or null when it may be published as it is. <paramref name="part"/> names the text, for example "pull request body".</summary>
    public static string? Refusal(string part, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            foreach (var form in Forms)
            {
                if (form.Regex.IsMatch(text))
                {
                    return Reason(part, form.What);
                }
            }

            foreach (Match match in AuthorizationHeader.Matches(text))
            {
                var value = match.Groups["val"].Value;
                if (!FileName.IsMatch(value) && !PathLike.IsMatch(value)
                    && (match.Groups["scheme"].Success || value.Any(char.IsDigit)))
                {
                    return Reason(part, "an authorization header");
                }
            }

            foreach (Match match in BearerCredential.Matches(text))
            {
                var value = match.Groups["val"].Value;
                if (!FileName.IsMatch(value) && !PathLike.IsMatch(value))
                {
                    return Reason(part, "a bearer credential");
                }
            }

            foreach (Match match in Pair.Matches(text))
            {
                if (LooksLikeSecret(match.Groups["val"].Value))
                {
                    return Reason(part, "a password, key or token value");
                }
            }

            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return $"The {part} could not be checked for secrets in time, so nothing was published. Shorten the text and try again.";
        }
    }

    /// <summary>Throws <see cref="PublishedTextRefusedException"/> with the reason when the text holds a secret.</summary>
    public static void Ensure(string part, string? text)
    {
        if (Refusal(part, text) is { } reason)
        {
            throw new PublishedTextRefusedException(reason);
        }
    }

    /// <summary>Checks the summary and every finding of a review: its file name and its text.</summary>
    public static void EnsureReview(PullRequestReview review)
    {
        Ensure("review summary", review.Summary);
        foreach (var line in review.Lines)
        {
            Ensure("review comment file", line.File);
            Ensure("review comment", line.Text);
        }
    }

    private static string Reason(string part, string what) =>
        $"The {part} holds {what}, so nothing was published. Take the secret out of the task text, or put the task back for a new attempt: it writes its summary and review again.";

    private static bool LooksLikeSecret(string raw)
    {
        var value = raw.Trim();
        if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
        {
            value = value[1..^1];
        }
        else
        {
            // Markdown marks, closing brackets, quotes and the full stop of a sentence are not part of the value.
            value = value.Trim('"', '\'', '*', '`', '_', ')', '.', ':', '!', '?');
        }

        // A C# null-forgiving "!" after a member access ("request.Token!") is trimmed above; one inside a word is a symbol.
        if (value.Length < 7 || value.Any(char.IsWhiteSpace) || value.StartsWith("[REDACTED", StringComparison.Ordinal)
            || value[0] is '$' or '<' or '{' or '%' or '(' || FileName.IsMatch(value) || AlgorithmName.IsMatch(value))
        {
            return false;
        }

        return value.Any(char.IsLetter) && value.Any(c => char.IsDigit(c) || "!@#$%^&*+=~".Contains(c, StringComparison.Ordinal));
    }
}
