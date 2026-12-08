using Autopilot.Core.Redaction;
using Autopilot.TestSupport;

namespace Autopilot.Core.Tests.Redaction;

[Collection(RunsAloneCollection.Name)]
public sealed class SecretRedactorTests
{
    private static string Gh => "ghp_" + new string('a', 36);
    private static string Pat => "abcdefg234567abcdefg234567abcdefg234567abcdefg234567";
    private static string Jwt => "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r";

    private static void AssertMasked(string input, string secret, string? expectedPlaceholder = null)
    {
        var output = SecretRedactor.Redact(input);
        Assert.DoesNotContain(secret, output);
        if (expectedPlaceholder is not null) Assert.Contains(expectedPlaceholder, output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Null_and_empty_are_safe()
    {
        Assert.Equal("", SecretRedactor.Redact((string?)null));
        Assert.Equal("", SecretRedactor.Redact(""));
        Assert.Equal("", SecretRedactor.Redact((Exception?)null));
    }

    [Fact]
    public void Github_token_is_masked() => AssertMasked($"token is {Gh} ok", Gh, SecretRedactor.Token);

    [Fact]
    public void Github_fine_grained_token_is_masked() =>
        AssertMasked("x github_pat_11ABCDEFG0abcdefghijklmnop_qrstuvwxyz1234 y", "github_pat_11ABCDEFG0", SecretRedactor.Token);

    [Fact]
    public void Azure_devops_pat_is_masked() => AssertMasked($"pat {Pat}.", Pat, SecretRedactor.Token);

    [Fact]
    public void Aws_access_key_is_masked() => AssertMasked("id AKIAIOSFODNN7EXAMPLE end", "AKIAIOSFODNN7EXAMPLE", SecretRedactor.Token);

    [Fact]
    public void Jwt_is_masked() => AssertMasked($"jwt={Jwt}", Jwt, SecretRedactor.Token);

    [Theory]
    [InlineData("Authorization: Bearer abcdef1234567890xyz")]
    [InlineData("authorization: bearer abcdef1234567890xyz")]
    [InlineData("AUTHORIZATION: BEARER abcdef1234567890xyz")]
    public void Bearer_token_is_masked_in_any_case(string input) => AssertMasked(input, "abcdef1234567890xyz", SecretRedactor.Token);

    [Fact]
    public void Private_key_block_is_masked_across_lines()
    {
        var text = "before\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA\nline2secret\n-----END RSA PRIVATE KEY-----\nafter";
        var output = SecretRedactor.Redact(text);
        Assert.Equal("before\n" + SecretRedactor.PrivateKey + "\nafter", output);
    }

    [Fact]
    public void Truncated_private_key_block_is_masked_to_the_end() =>
        AssertMasked("x\n-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkq", "MIIEvQIBADANBgkq", SecretRedactor.PrivateKey);

    [Theory]
    [InlineData("password=hunter2", "hunter2")]
    [InlineData("PASSWORD: hunter2", "hunter2")]
    [InlineData("db_password = hunter2", "hunter2")]
    [InlineData("api_key=sk_test_12345", "sk_test_12345")]
    [InlineData("ApiKey: s3cr3tvalue", "s3cr3tvalue")]
    [InlineData("client_secret='p@ss w0rd'", "p@ss w0rd")]
    [InlineData("access_token=zzz999", "zzz999")]
    public void Key_value_secrets_are_masked(string input, string secret) => AssertMasked(input, secret, SecretRedactor.Secret);

    [Fact]
    public void Key_name_is_kept_so_the_report_stays_readable() =>
        Assert.Equal("password=" + SecretRedactor.Secret, SecretRedactor.Redact("password=hunter2"));

    [Fact]
    public void Sql_connection_string_is_masked()
    {
        var output = SecretRedactor.Redact("conn: Server=db.internal,1433;Database=app;User Id=sa;Password=Sup3rSecret!;Encrypt=true");
        Assert.DoesNotContain("Sup3rSecret", output);
        Assert.DoesNotContain("db.internal", output);
        Assert.Contains(SecretRedactor.ConnectionString, output);
    }

    [Fact]
    public void Storage_connection_string_is_masked() =>
        AssertMasked("DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=QUJDREVGRw==;EndpointSuffix=core.windows.net", "QUJDREVGRw", SecretRedactor.ConnectionString);

    [Fact]
    public void Connection_string_without_password_is_not_swallowed()
    {
        var text = "Server=localhost;Database=app;Trusted_Connection=True";
        Assert.DoesNotContain("Password", SecretRedactor.Redact(text));
    }

    [Fact]
    public void Url_with_user_and_password_is_masked()
    {
        var output = SecretRedactor.Redact("clone https://bob:p4ss@git.example.com/repo.git now");
        Assert.DoesNotContain("p4ss", output);
        Assert.DoesNotContain("bob", output);
        Assert.Contains("https://" + SecretRedactor.Credentials + "@", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Email_is_masked() => AssertMasked("contact john.doe+tag@sub.example.co.uk please", "john.doe", SecretRedactor.Email);

    [Fact]
    public void Unicode_email_is_masked() => AssertMasked("пользователь@пример.рф и jörg@münchen.de", "jörg", SecretRedactor.Email);

    [Theory]
    [InlineData(@"opened C:\Users\ipoli\AppData\Local\x.json now", "ipoli")]
    [InlineData(@"opened C:\Users\John Smith\Documents\x.json now", "Smith")]
    [InlineData("opened c:/Users/ipoli/repo/a.cs now", "ipoli")]
    [InlineData(@"at D:\Work\Secret Project\a.cs", "Work")]
    [InlineData(@"share \\fileserver\team\plans.docx here", "fileserver")]
    [InlineData("opened /home/alice/.ssh/id_rsa now", "alice")]
    [InlineData("opened /Users/alice/Library/x now", "alice")]
    [InlineData("opened ~/projects/x now", "projects")]
    [InlineData("tmp /tmp/build-1234/out.log done", "build-1234")]
    public void Local_paths_are_masked(string input, string leaked)
    {
        var output = SecretRedactor.Redact(input);
        Assert.DoesNotContain(leaked, output);
        Assert.Contains(SecretRedactor.Path, output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Stack_trace_line_keeps_line_number()
    {
        var output = SecretRedactor.Redact(@"   at Foo.Bar() in C:\Users\ipoli\src\Foo.cs:line 12");
        Assert.DoesNotContain("ipoli", output);
        Assert.EndsWith(":line 12", output);
    }

    [Theory]
    [InlineData("connect to 192.168.1.20 failed", "192.168.1.20")]
    [InlineData("connect to 10.0.0.1:5432 failed", "10.0.0.1")]
    [InlineData("addr 2001:0db8:85a3:0000:0000:8a2e:0370:7334 x", "8a2e")]
    [InlineData("addr fe80::1 x", "fe80")]
    [InlineData("loopback ::1 x", "::1")]
    public void Ip_addresses_are_masked(string input, string leaked) => AssertMasked(input, leaked, SecretRedactor.Ip);

    [Theory]
    [InlineData("failed to reach build01.corp.contoso.com port", "contoso")]
    [InlineData("see https://git.myfirm.net/team/repo", "myfirm")]
    [InlineData("host SERVER.MYFIRM.LOCAL down", "MYFIRM")]
    public void Host_names_are_masked(string input, string leaked) => AssertMasked(input, leaked, SecretRedactor.Host);

    [Theory]
    [InlineData("Hello world, this is a normal sentence.")]
    [InlineData("Build 1.2.3 finished in 12:30:45 with 0 errors; see System.IO.File and System.Net.Http.")]
    [InlineData("Exception in Foo::Bar at line 12. std::string is fine.")]
    [InlineData("The author wrote a note about tokens of appreciation and secret santa.")]
    [InlineData("Привет, мир! ünïcödé 日本語 text")]
    [InlineData("Program.cs, readme.md and a/b are plain.")]
    [InlineData("The basic authentication bearer concept is explained in the docs.")]
    [InlineData("Use basic authentication or bearer authentication for the API.")]
    [InlineData("")]
    public void Innocent_text_is_unchanged(string input) => Assert.Equal(input, SecretRedactor.Redact(input));

    [Fact]
    public void Redaction_is_idempotent_for_a_mixed_text()
    {
        var text = $"user a@b.com pw password=x1 {Gh} {Jwt} https://u:p@h.example.com/a C:\\Users\\bob\\x 10.1.2.3 Server=s;Password=p;";
        var once = SecretRedactor.Redact(text);
        Assert.Equal(once, SecretRedactor.Redact(once));
    }

    [Fact]
    public void Several_secrets_in_one_line_are_all_masked()
    {
        var text = $"a@b.com,{Gh};password=hunter2&token=tok12345 10.0.0.9 /home/bob/x";
        var output = SecretRedactor.Redact(text);
        foreach (var leaked in new[] { "a@b.com", Gh, "hunter2", "tok12345", "10.0.0.9", "bob" })
            Assert.DoesNotContain(leaked, output);
    }

    [Fact]
    public void Secrets_inside_json_are_masked_and_json_shape_is_kept()
    {
        var json = $"{{\"password\":\"hunter2\",\"user\":\"u\",\"token\":\"{Gh}\",\"mail\":\"x@y.org\",\"n\":1}}";
        var output = SecretRedactor.Redact(json);
        Assert.DoesNotContain("hunter2", output);
        Assert.DoesNotContain(Gh, output);
        Assert.DoesNotContain("x@y.org", output);
        Assert.Contains("\"user\":\"u\"", output);
        Assert.Contains("\"n\":1", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Secrets_in_url_query_are_masked_and_following_params_kept()
    {
        var output = SecretRedactor.Redact("https://x.example.com/api?api_key=abc123&page=2");
        Assert.DoesNotContain("abc123", output);
        Assert.Contains("&page=2", output);
    }

    [Theory]
    [InlineData("(password=hunter2)")]
    [InlineData("\"x\" is the password: hunter2.")]
    [InlineData("[token=hunter2]")]
    [InlineData("<secret>x</secret> secret=hunter2,")]
    public void Secrets_next_to_punctuation_are_masked(string input) => AssertMasked(input, "hunter2");

    [Fact]
    public void Multi_line_values_each_line_is_masked()
    {
        var text = "line1\npassword=first1\nmiddle\nsecret: second2\r\nend";
        var output = SecretRedactor.Redact(text);
        Assert.DoesNotContain("first1", output);
        Assert.DoesNotContain("second2", output);
        Assert.Contains("middle", output);
        Assert.Contains("end", output);
    }

    [Fact]
    public void Mixed_case_keys_are_masked() => AssertMasked("PassWord=Hunter2 and API_KEY=Zed99", "Hunter2");

    [Theory]
    [InlineData("a")]
    [InlineData("a.")]
    [InlineData("a@")]
    [InlineData("password")]
    [InlineData("password=")]
    [InlineData("-----BEGIN PRIVATE KEY-----")]
    [InlineData("1.")]
    [InlineData("ab:")]
    [InlineData("Server=a;")]
    [InlineData("https://")]
    [InlineData("x@")]
    [InlineData("password=\"")]
    [InlineData("secret='")]
    [InlineData("/")]
    [InlineData("Basic ")]
    [InlineData("authorization:")]
    public void Very_long_input_does_not_backtrack_catastrophically(string unit)
    {
        // No time is asserted here. Each pattern has its own match timeout, and a pattern that backtracks badly on a
        // text this long runs into it, which the redactor reports as Unprocessable. That timeout counts wall-clock
        // time, so the text is no longer than the check needs: the slowest case stays far below it on an idle
        // machine and keeps room on a busy one (docs/TESTING.md).
        // 15_000 units, not 30_000: on a shared macOS runner the "password" case ran into the 2 s match timeout on the
        // longer text although the pattern does not backtrack. A text half as long still shows a pattern that goes
        // quadratic or worse, and leaves room on a slow machine.
        var text = string.Concat(Enumerable.Repeat(unit, 15_000));
        var output = SecretRedactor.Redact(text);
        Assert.NotEqual(SecretRedactor.Unprocessable, output);
    }

    [Fact]
    public void Exception_report_covers_message_stack_trace_and_inner_exceptions()
    {
        Exception ex;
        try
        {
            try { throw new InvalidOperationException("inner failed for inner@corp.com password=innerpw"); }
            catch (Exception inner) { throw new ApplicationException($"outer {Gh} at 10.9.8.7", inner); }
        }
        catch (Exception e) { ex = e; }

        var output = SecretRedactor.Redact(ex);
        Assert.Contains("ApplicationException", output);
        Assert.Contains("InvalidOperationException", output);
        Assert.Contains("inner exception", output);
        Assert.Contains(" at ", output); // stack trace is kept
        foreach (var leaked in new[] { Gh, "inner@corp.com", "innerpw", "10.9.8.7" })
            Assert.DoesNotContain(leaked, output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Exception_stack_trace_paths_are_masked()
    {
        Exception ex;
        try { Thrower(); ex = null!; }
        catch (Exception e) { ex = e; }

        // The raw trace carries a real source path (needs debug info, which test builds have).
        var raw = ex.StackTrace ?? "";
        Assert.Contains(" in ", raw);
        var dir = System.IO.Path.GetDirectoryName(new System.Diagnostics.StackTrace(true).GetFrame(0)!.GetFileName())!;
        Assert.Contains(dir, raw);

        var output = SecretRedactor.Redact(ex);
        Assert.DoesNotContain(dir, output);
        Assert.Contains(SecretRedactor.Path, output);
        Assert.True(output.Contains(":line ", StringComparison.Ordinal), output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    private static void Thrower() => throw new InvalidOperationException("boom");

    [Fact]
    public void RedactException_and_RedactReport_match_Redact()
    {
        var ex = new InvalidOperationException("password=zz1");
        Assert.Equal(SecretRedactor.Redact(ex), SecretRedactor.RedactException(ex));
        Assert.Equal(SecretRedactor.Redact(ex), SecretRedactor.RedactReport(ex));
        Assert.Equal(SecretRedactor.Redact("a@b.com"), SecretRedactor.RedactReport("a@b.com"));
    }

    [Theory]
    [InlineData("Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA", "Authorization: Basic " + SecretRedactor.Token)]
    [InlineData("authorization: Negotiate YIIabc123", "YIIabc123", "authorization: Negotiate " + SecretRedactor.Token)]
    [InlineData("Authorization: Bearer abcdef1234567890xyz", "abcdef1234567890xyz", "Authorization: Bearer " + SecretRedactor.Token)]
    [InlineData("Authorization: rawsecret99", "rawsecret99", "Authorization: " + SecretRedactor.Token)]
    public void Authorization_header_is_masked_for_any_scheme(string input, string leaked, string expected)
    {
        var output = SecretRedactor.Redact(input);
        Assert.DoesNotContain(leaked, output);
        Assert.Equal(expected, output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Basic_credentials_outside_a_header_are_masked() =>
        AssertMasked("sent Basic dXNlcjpwYXNzd29yZA== to it", "dXNlcjpwYXNzd29yZA", "Basic " + SecretRedactor.Token);

    [Theory]
    [InlineData("sk_live_abcdefghij1234567890")]
    [InlineData("AIzaSyA-1234567890abcdefghijklmnopqrstu")]
    [InlineData("npm_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("xoxb-1234567890-abcdefghij")]
    public void Other_vendor_tokens_are_masked(string tokenText) => AssertMasked($"key {tokenText} end", tokenText, SecretRedactor.Token);

    [Fact]
    public void Windows_host_names_are_masked() => AssertMasked("machine DESKTOP-AB12CD3 and LAPTOP-9XYZ77Q", "AB12CD3", SecretRedactor.Host);

    [Fact]
    public void Url_host_is_masked_even_without_a_known_tld()
    {
        var output = SecretRedactor.Redact("open http://buildbox:8080/job/1 now");
        Assert.Equal("open http://" + SecretRedactor.Host + ":8080/job/1 now", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Escaped_json_values_are_masked()
    {
        var text = "{\"log\":\"{\\\"password\\\":\\\"hunter2\\\",\\\"n\\\":1}\"}";
        var output = SecretRedactor.Redact(text);
        Assert.DoesNotContain("hunter2", output);
        Assert.Contains("\\\"n\\\":1", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Multi_line_quoted_secret_is_fully_masked()
    {
        var text = "before\npassword=\"first line\nsecond line\r\nthird line\" after";
        var output = SecretRedactor.Redact(text);
        Assert.Equal("before\npassword=\"" + SecretRedactor.Secret + "\" after", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Multi_line_single_quoted_secret_is_fully_masked()
    {
        var output = SecretRedactor.Redact("secret: 'a\nb\nc' end");
        Assert.Equal("secret: '" + SecretRedactor.Secret + "' end", output);
    }

    [Fact]
    public void Unterminated_quoted_password_is_masked_to_the_end_of_the_line()
    {
        var output = SecretRedactor.Redact("password=\"never closed\nnext line");
        Assert.DoesNotContain("never closed", output);
        Assert.Contains("next line", output);
        Assert.Equal(output, SecretRedactor.Redact(output));
    }

    [Fact]
    public void Unicode_around_a_secret_is_kept_and_secret_masked()
    {
        var output = SecretRedactor.Redact("пароль 🔒 password=hunter2 конец ✓");
        Assert.Equal("пароль 🔒 password=" + SecretRedactor.Secret + " конец ✓", output);
    }

    [Fact]
    public void Placeholders_are_stable_exact_strings()
    {
        Assert.Equal("[REDACTED:token]", SecretRedactor.Token);
        Assert.Equal("[REDACTED:secret]", SecretRedactor.Secret);
        Assert.Equal("[REDACTED:email]", SecretRedactor.Email);
        Assert.Equal("[REDACTED:path]", SecretRedactor.Path);
        Assert.Equal("[REDACTED:ip]", SecretRedactor.Ip);
        Assert.Equal("[REDACTED:host]", SecretRedactor.Host);
        Assert.Equal("[REDACTED:private-key]", SecretRedactor.PrivateKey);
        Assert.Equal("[REDACTED:connection-string]", SecretRedactor.ConnectionString);
        Assert.Equal("[REDACTED:credentials]", SecretRedactor.Credentials);
        Assert.Equal("mail [REDACTED:email].", SecretRedactor.Redact("mail a.b@x.org."));
        Assert.Equal("ip [REDACTED:ip] up", SecretRedactor.Redact("ip 10.1.2.3 up"));
        Assert.Equal("t " + SecretRedactor.Token, SecretRedactor.Redact("t " + Gh));
    }

    [Fact]
    public void Connection_string_exact_output()
    {
        Assert.Equal("c: " + SecretRedactor.ConnectionString, SecretRedactor.Redact("c: Server=s;Database=d;Password=p"));
    }

    [Fact]
    public void Aggregate_exception_inner_exceptions_are_masked()
    {
        var agg = new AggregateException(new Exception("a password=one1"), new Exception("b token=two2"));
        var output = SecretRedactor.Redact(agg);
        Assert.DoesNotContain("one1", output);
        Assert.DoesNotContain("two2", output);
    }

    [Fact]
    public void Deep_inner_exception_chain_terminates()
    {
        Exception ex = new("leaf password=deep1");
        for (var i = 0; i < 200; i++) ex = new Exception("level " + i, ex);
        var output = SecretRedactor.Redact(ex);
        Assert.Contains("[inner exceptions truncated]", output);
        Assert.DoesNotContain("deep1", output);
    }

    [Theory]
    [InlineData("ghp_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("password=hunter2", true)]
    [InlineData("https://user:pass@example.com/x", true)]
    [InlineData("Server=db;Database=x;Password=y;", true)]
    [InlineData(@"C:\Users\me\work", false)]
    [InlineData("https://example.com/a", false)]
    [InlineData("me@example.com 10.0.0.1", false)]
    [InlineData("4000", false)]
    public void ContainsSecret_counts_secrets_but_not_paths_hosts_or_addresses(string text, bool expected) =>
        Assert.Equal(expected, SecretRedactor.ContainsSecret(text));
}
