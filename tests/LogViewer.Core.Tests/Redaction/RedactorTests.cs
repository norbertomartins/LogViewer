using System.Text.Json;
using LogViewer.Core.Redaction;
using LogViewer.Core.Structured;

namespace LogViewer.Core.Tests.Redaction;

public sealed class RedactorTests
{
    // Vendor-shaped values are assembled so that secret scanners don't flag this file.
    private static readonly string AwsKey = "AKIA" + "ABCDEFGHIJKLMNOP";
    private static readonly string GitHubToken = "ghp" + "_" + "abcdefghijklmnopqrstuvwxyz0123456789";
    private static readonly string SlackToken = "xox" + "b-1234567890-abcdefghij";
    private static readonly string Jwt = "eyJ" + "hbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl";

    private static Redactor Create(params RedactionRule[] rules) => new(new RedactionSettings { Enabled = true, CustomRules = [.. rules] });

    [Theory]
    [InlineData("password=hunter2", "password=[SECRET-1]")]
    [InlineData("DB_PASSWORD=hunter2 next", "DB_PASSWORD=[SECRET-1] next")]
    [InlineData("userPassword: hunter2,", "userPassword: [SECRET-1],")]
    [InlineData("passwd=hunter2 pwd=hunter3", "passwd=[SECRET-1] pwd=[SECRET-2]")]
    [InlineData("""{"password":"hunter 2"}""", """{"password":"[SECRET-1]"}""")]
    [InlineData("""{"password":"a\"b c","user":"bob"}""", """{"password":"[SECRET-1]","user":"bob"}""")]
    [InlineData("""{"msg":"{\"password\":\"hunter2\",\"user\":\"bob\"}"}""", """{"msg":"{\"password\":\"[SECRET-1]\",\"user\":\"bob\"}"}""")]
    [InlineData("""{"client_secret": 123456}""", """{"client_secret": [SECRET-1]}""")]
    [InlineData("""{"secret":{"a":"x","b":[1,2]},"ok":1}""", """{"secret":[SECRET-1],"ok":1}""")]
    [InlineData("Server=x;Password=my pass word;Timeout=5", "Server=x;Password=[SECRET-1];Timeout=5")]
    [InlineData("AccountName=a;AccountKey=abc+def/ghi==;Suffix=x", "AccountName=a;AccountKey=[SECRET-1];Suffix=x")]
    [InlineData("GET /x?token=abc123def&page=2", "GET /x?token=[SECRET-1]&page=2")]
    [InlineData("?sv=2020&sig=Zm9vYmFy%3D&se=1", "?sv=2020&sig=[SECRET-1]&se=1")]
    [InlineData("access_token=abc.def refresh_token: ghi id_token=jkl", "access_token=[SECRET-1] refresh_token: [SECRET-2] id_token=[SECRET-3]")]
    [InlineData("api key: 12345 X-Api-Key: 67890", "api key: [SECRET-1] X-Api-Key: [SECRET-2]")]
    [InlineData("session id=9f8e7d6c", "session id=[SECRET-1]")]
    [InlineData("Authorization: Bearer abc123def456", "Authorization: Bearer [SECRET-1]")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "Authorization: Basic [SECRET-1]")]
    [InlineData("""{"Authorization":"Bearer abc123def456"}""", """{"Authorization":"Bearer [SECRET-1]"}""")]
    [InlineData("sending header bearer abc123def456 now", "sending header bearer [SECRET-1] now")]
    [InlineData("Cookie: sid=abc; theme=dark", "Cookie: [SECRET-1]")]
    [InlineData("postgres://admin:s3cr3t@db.example.com/app", "postgres://[SECRET-1]@db.example.com/app")]
    [InlineData("tool --password hunter2 --verbose", "tool --password [SECRET-1] --verbose")]
    [InlineData("<Password>hunter2</Password>", "<Password>[SECRET-1]</Password>")]
    public void Secrets_AreHidden_KeepingTheKey(string line, string expected) => Assert.Equal(expected, Create().RedactLine(line));

    [Fact]
    public void WellKnownShapes_AreHidden()
    {
        foreach (var secret in new[] { AwsKey, GitHubToken, SlackToken, Jwt, "AIza" + new string('a', 35), "sk-" + new string('b', 32) })
        {
            Assert.Equal("using [SECRET-1] now", Create().RedactLine($"using {secret} now"));
        }
    }

    [Theory]
    [InlineData("System.Threading.CancellationToken cancellationToken")]
    [InlineData("CancellationToken: None, token count: 5 tokens=512 max_tokens: 100")]
    [InlineData("password reset requested for the account")]
    [InlineData("password=null pwd: \"\" secret=true apiKey=false token: ***")]
    [InlineData("at Foo, Version=8.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a")]
    [InlineData("nextPageToken=abc continuationToken: xyz")]
    [InlineData("Basic authentication is required; the bearer token expired")]
    [InlineData("key=Enter id=5 config=prod task-id: 7")]
    [InlineData("12:34:56.789 took 00:00:01 mac 00:1A:2B:3C:4D:5E at Foo::Bar() std::abc")]
    [InlineData("version 1.2.3.4 v10.0.0.1 build 1.2.3.4.5 value 999.1.1.1")]
    [InlineData("listening on 127.0.0.1:80, ::1, 0.0.0.0 and [::]:443")]
    [InlineData("see https://example.com/a?b=c and git@ localhost")]
    public void HarmlessText_IsLeftAlone(string line) => Assert.Equal(line, Create().RedactLine(line));

    [Theory]
    [InlineData("from 10.1.2.3:8080", "from [IP-1]:8080")]
    [InlineData("from [2001:db8::1]:443", "from [[IP-1]]:443")]
    [InlineData("addr:fe80::1%eth0 down", "addr:[IP-1] down")]
    [InlineData("peer ::ffff:192.168.1.1.", "peer [IP-1].")]
    [InlineData("2001:0db8:0000:0000:0000:ff00:0042:8329: refused", "[IP-1]: refused")]
    public void IpAddresses_AreHidden(string line, string expected) => Assert.Equal(expected, Create().RedactLine(line));

    [Fact]
    public void SameValue_GetsTheSamePlaceholder_AcrossLines_AndOccurrencesAreCounted()
    {
        var redactor = Create();

        Assert.Equal("[EMAIL-1] [EMAIL-2] [IP-1]", redactor.RedactLine("Ana@x.com bob@x.com 10.0.0.1"));
        Assert.Equal("[IP-2] [IP-1] [EMAIL-1]", redactor.RedactLine("10.0.0.2 10.0.0.1 ana@X.com"));

        Assert.Equal(new RedactionSummary(0, 3, 3, 0, 0), redactor.Summary);
    }

    [Fact]
    public void EachKind_CanBeTurnedOff()
    {
        var redactor = new Redactor(new RedactionSettings { HideEmails = false, HideIpAddresses = false, HideSecrets = false });

        const string Line = "password=hunter2 a@b.com 10.0.0.1";
        Assert.Equal(Line, redactor.RedactLine(Line));
    }

    [Fact]
    public void OverlappingDetections_AreMergedIntoOne_AndPlaceholdersAreNotScannedAgain()
    {
        var redactor = Create(new RedactionRule { Name = "host", Pattern = "x.com/abc" }, new RedactionRule { Name = "n", Pattern = "EMAIL" });

        Assert.Equal("[HOST-1] end", redactor.RedactLine("ana@x.com/abc end"));
    }

    [Fact]
    public void ASecretFoundOnce_IsHiddenElsewhereInTheSameLine()
    {
        Assert.Equal("login with [SECRET-1] (password=[SECRET-1])", Create().RedactLine("login with hunter2 (password=hunter2)"));
        Assert.Equal("login with [SECRET-1]", Create().RedactLine("login with hunter2", ["hunter2"]));
        Assert.Equal("pin [SECRET-1] of 4212", Create().RedactLine("pin 42 of 4212", ["42"]));
    }

    [Fact]
    public void CustomRules_HideTheValueGroupOrTheWholeMatch_AndNameThePlaceholder()
    {
        var redactor = Create(
            new RedactionRule { Name = "Customer id", Pattern = @"customer=(?<value>\d+)", IsRegex = true },
            new RedactionRule { Name = "a/b:c", Pattern = "Acme (Ltd)" },
            new RedactionRule { Name = "exact", Pattern = "Zed", IsCaseSensitive = true },
            new RedactionRule { Name = "empty", Pattern = "q*", IsRegex = true },
            new RedactionRule { Name = "off", Pattern = "keep", IsEnabled = false });

        Assert.Equal(
            "customer=[CUSTOMER_ID-1] of [A_B_C-1] zed [EXACT-1] keep",
            redactor.RedactLine("customer=42 of acme (ltd) zed Zed keep"));
        Assert.Equal(3, redactor.Summary.Custom);
    }

    [Fact]
    public void InvalidEnabledRule_Throws_AndADisabledOneDoesNot()
    {
        var invalid = new RedactionRule { Name = "bad", Pattern = "(", IsRegex = true };

        Assert.Equal("bad", Assert.Throws<InvalidRedactionRuleException>(() => Create(invalid)).RuleName);
        Assert.NotNull(RedactionRule.Validate(invalid));
        Assert.NotNull(RedactionRule.Validate(new RedactionRule()));

        invalid.IsEnabled = false;
        Create(invalid);
    }

    [Fact]
    public void ARuleThatTimesOut_HidesTheWholeLine_AndEventuallyAbortsTheOperation()
    {
        var settings = new RedactionSettings { CustomRules = [new RedactionRule { Name = "slow", Pattern = @"^(a+)+\1$b", IsRegex = true }] };
        var redactor = new Redactor(settings, TimeSpan.FromMilliseconds(5));
        var line = new string('a', 40) + "!";

        Assert.Equal(Redactor.HiddenLine, redactor.RedactLine(line));
        Assert.Equal(1, redactor.Summary.HiddenLines);
        Assert.Throws<RedactionException>(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                redactor.RedactLine(line);
            }
        });
    }

    [Fact]
    public void PrivateKey_IsHiddenUntilItsEnd_AcrossLinesAndInOneLine()
    {
        var redactor = Create();
        var lines = new[] { "key: -----BEGIN RSA PRIVATE KEY-----", "MIIEowIBAAKCAQEA", "abcd+/==", "-----END RSA PRIVATE KEY----- done" };

        var result = lines.Select(l => redactor.RedactLine(l)).ToList();

        Assert.Equal(["key: -----BEGIN RSA PRIVATE KEY-----", "[SECRET-1]", "[SECRET-1]", "-----END RSA PRIVATE KEY----- done"], result);
        Assert.Equal(1, redactor.Summary.Secrets);
        Assert.Equal(
            "-----BEGIN PRIVATE KEY-----[SECRET-2]-----END PRIVATE KEY-----",
            redactor.RedactLine(@"-----BEGIN PRIVATE KEY-----\nMIIE\n-----END PRIVATE KEY-----"));
    }

    [Fact]
    public void PrivateKey_WithItsEndFilteredOut_StopsAtTheFirstOrdinaryLine_AndKeepsLogPrefixes()
    {
        var redactor = Create();
        redactor.RedactLine("-----BEGIN PRIVATE KEY-----");

        Assert.Equal("12:00 INFO [SECRET-1]", redactor.RedactLine("12:00 INFO " + new string('A', 64)));
        Assert.Equal("12:00 INFO server started", redactor.RedactLine("12:00 INFO server started"));
        Assert.Equal("abcd", redactor.RedactLine("abcd"));
    }

    [Fact]
    public void Redact_KeepsLineEndings_AndARangeIsDetectedWithItsContext()
    {
        Assert.Equal("a\r\npassword=[SECRET-1]\nb\n", Create().Redact("a\r\npassword=hunter2\nb\n"));

        const string Text = "password=hunter2 ok";
        Assert.Equal("[SECRET-1] o", Create().RedactRange(Text, 9, 9));
        Assert.Equal("[SECRET-1]", Create().RedactRange(Text, 11, 3));
        Assert.Equal("ok", Create().RedactRange(Text, 17, 2));
    }

    [Fact]
    public void RedactEvent_HidesSensitiveProperties_AndTheirValuesEverywhere()
    {
        var structured = new StructuredLogEvent(
            null,
            "Information",
            "login with {Password}",
            "login with \"hunter2\"",
            "Exception: bad hunter2 / tok-99",
            new Dictionary<string, string>
            {
                ["Password"] = "hunter2",
                ["ApiKey"] = """{"v":"tok-99","n":[77777]}""",
                ["User"] = "ana@x.com",
                ["Count"] = "77777 items",
                ["IsSecret"] = "false",
            });

        var redacted = Create().RedactEvent(structured);
        var json = JsonSerializer.Serialize(redacted);

        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("tok-99", json);
        Assert.DoesNotContain("77777", json);
        Assert.DoesNotContain("ana@x.com", json);
        Assert.Equal("[SECRET-1]", redacted.Properties["Password"]);
        Assert.Equal("false", redacted.Properties["IsSecret"]);
        Assert.Equal("login with \"[SECRET-1]\"", redacted.RenderedMessage);
    }

    [Theory]
    [InlineData("Password", true)]
    [InlineData("http.request.header.Set-Cookie", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("CancellationToken", false)]
    [InlineData("Tokens", false)]
    [InlineData("Design", false)]
    public void SensitiveNames_AreRecognised(string name, bool expected) => Assert.Equal(expected, SensitiveNames.IsSensitive(name));
}
