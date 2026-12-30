using System.Diagnostics;
using LogViewer.Core.Analysis;
using LogViewer.Core.Redaction;
using LogViewer.Core.Reporting;

namespace LogViewer.Core.Tests.Redaction;

/// <summary>Regressions for leaks, over-hiding and slow inputs found in review.</summary>
public sealed class RedactorLeakTests
{
    private static Redactor Create() => new(new RedactionSettings { Enabled = true });

    [Theory]
    [InlineData("password=P@ss&w0rd!", "password=[SECRET-1]")]
    [InlineData("password=Sup3r;Secret", "password=[SECRET-1]")]
    [InlineData("Password=abc def;Server=x", "Password=[SECRET-1];Server=x")]
    [InlineData("Cookie: a=1; sid=\"abcdef\"; auth=zzz", "Cookie: [SECRET-1]")]
    [InlineData("Authorization: Digest username=\"bob\", response=\"6629fae49393a05397450978507c4ef1\"", "Authorization: Digest [SECRET-1]")]
    [InlineData("""{"Cookie":"a=1; sid=\"abcdef\"","n":1}""", """{"Cookie":"[SECRET-1]","n":1}""")]
    [InlineData("""{"h":"Cookie: a=1; sid=\"abcdef\"; auth=zzz","n":1}""", """{"h":"Cookie: [SECRET-1]","n":1}""")]
    [InlineData("amqp://user:pa#ss@host", "amqp://[SECRET-1]@host")]
    [InlineData("postgres://user:p@ss/word@host/db", "postgres://[SECRET-1]@host/db")]
    [InlineData("""<add key="Password" value="hunter2"/>""", """<add key="Password" value="[SECRET-1]"/>""")]
    [InlineData("""<add value="hunter2" key="Password"/>""", """<add value="[SECRET-1]" key="Password"/>""")]
    [InlineData("""{"name":"password","value":"hunter2"}""", """{"name":"password","value":"[SECRET-1]"}""")]
    [InlineData("""{"key":"password","value":"hunter2"}""", """{"key":"password","value":"[SECRET-1]"}""")]
    [InlineData("""{"value":"hunter2","name":"password"}""", """{"value":"[SECRET-1]","name":"password"}""")]
    [InlineData("curl -u admin:hunter2 https://x.test", "curl -u [SECRET-1] https://x.test")]
    [InlineData("curl --user admin:hunter2 https://x.test", "curl --user [SECRET-1] https://x.test")]
    [InlineData("client_secret%3Dabc", "client_secret%3D[SECRET-1]")]
    [InlineData("""apiKeys: ["abc123456"]""", "apiKeys: [SECRET-1]")]
    [InlineData("PWD=Xy7/kq!", "PWD=[SECRET-1]")]
    [InlineData("password=expired", "password=[SECRET-1]")]
    [InlineData("password: correcthorse", "password: [SECRET-1]")]
    public void Leaks_AreClosed(string line, string expected) => Assert.Equal(expected, Create().RedactLine(line));

    [Theory]
    [InlineData("http://host:8080/path?mail=a@b.com", "http://host:8080/path?mail=[EMAIL-1]")]
    [InlineData("http://host/path?mail=a@b.com", "http://host/path?mail=[EMAIL-1]")]
    public void AnAtSignInAQuery_IsNotUserInfo(string line, string expected) => Assert.Equal(expected, Create().RedactLine(line));

    [Theory]
    [InlineData("PWD: /var/lib")]
    [InlineData("pwd=/home/bob/project")]
    [InlineData(@"PWD=C:\x")]
    [InlineData("the token: expired")]
    [InlineData("password: required")]
    [InlineData("password: user not found")]
    [InlineData("icon@2x.png")]
    [InlineData("pkg@1.2.3.tgz")]
    [InlineData("OID 1.3.6.1")]
    public void OverHiding_IsAvoided(string line) => Assert.Equal(line, Create().RedactLine(line));

    [Fact]
    public void AKeyWithoutItsBegin_IsHidden_ButAHexHashIsNot()
    {
        var body = "MIIEowIBAAKCAQEAu1SU1LfVLPHCozMxH2Mo4lgOEePzNm0tRgeLezV6ffAt0gun";
        var wide = body + "VTLw7onLRnrq";
        var hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        var redactor = Create();

        Assert.Equal("[SECRET-1]", redactor.RedactLine(body));
        Assert.Equal("[SECRET-1]", redactor.RedactLine("q7Hn+Zk="));
        Assert.Equal("done.", redactor.RedactLine("done."));
        Assert.Equal("[SECRET-2]", Create().Redact(wide).Replace("-1]", "-2]"));
        Assert.Equal(hash, Create().RedactLine(hash));
        Assert.Equal(hash.ToUpperInvariant(), Create().RedactLine(hash.ToUpperInvariant()));
        Assert.Equal("[SECRET-1]\n-----END PRIVATE KEY-----", Create().Redact(body + "\n-----END PRIVATE KEY-----"));
    }

    [Fact]
    public void ASecretFoundOnOneLine_IsHiddenOnTheOthers_OnlyWhenLongEnough()
    {
        var redactor = Create();
        const string Text = "retrying with Tr0ub4dor&3 for admin\npassword=Tr0ub4dor&3 user=x\npwd=admin\nadmin again";

        var result = redactor.Redact(Text);

        Assert.Equal("retrying with [SECRET-1] for admin\npassword=[SECRET-1] user=x\npwd=[SECRET-2]\nadmin again", result);
    }

    [Fact]
    public void ReportValues_FoundInOneExcerpt_AreHiddenInTheOthers()
    {
        var report = new IncidentReport(
            "t", "p", DateTimeOffset.UnixEpoch, 9, 0, 0,
            [
                new IncidentReportExcerpt([new IncidentReportLine(1, "sent hunter2222", true, false, null)]),
                new IncidentReportExcerpt([new IncidentReportLine(8, "password=hunter2222", true, false, null)]),
            ],
            Array.Empty<ExceptionGroup>(), 0);

        var markdown = IncidentReportFormatter.ToMarkdown(Create().RedactReport(report));

        Assert.DoesNotContain("hunter2222", markdown);
    }

    [Theory]
    [InlineData("cookie: ")]
    [InlineData("password=")]
    [InlineData("password=a1 ")]
    [InlineData("password=x;")]
    [InlineData("password: \"")]
    [InlineData("authorization: ")]
    [InlineData("\"password\":{")]
    [InlineData("{\"")]
    [InlineData("\\\"")]
    [InlineData("://")]
    [InlineData("a://u:p@")]
    [InlineData("<add key=")]
    [InlineData("<a ")]
    [InlineData("a@b.co ")]
    [InlineData("a@")]
    [InlineData("1.2.3.4 ")]
    [InlineData("::")]
    [InlineData("-----BEGIN PRIVATE KEY----------END PRIVATE KEY-----")]
    [InlineData("\"name\":\"password\",\"value\":\"")]
    public void AnAdversarialOneMegabyteLine_IsRedactedQuickly(string token)
    {
        var line = string.Concat(Enumerable.Repeat(token, 1_000_000 / token.Length));
        var watch = Stopwatch.StartNew();

        Create().Redact(line);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{token}: {watch.ElapsedMilliseconds} ms");
    }
}
