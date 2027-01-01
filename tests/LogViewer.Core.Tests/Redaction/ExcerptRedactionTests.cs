using LogViewer.Core.Redaction;

namespace LogViewer.Core.Tests.Redaction;

public sealed class ExcerptRedactionTests
{
    private static readonly RedactionSettings Settings = new() { Enabled = true };

    [Fact]
    public void AValueCutByTheExcerpt_IsHiddenWhole_AndNumberedLikeElsewhere()
    {
        var secret = "abcdefghij0123456789ABCDEFGHIJ";
        var line = "x password=" + secret + " tail";
        var start = line.IndexOf("0123", StringComparison.Ordinal); // the key and half of the value are left out
        var excerpted = new Redactor(Settings).AnalyzeExcerpt(line, start, line.Length - start)!;

        var redactor = new Redactor(Settings);
        redactor.Collect("password=somethingElse123");
        redactor.Collect(excerpted);
        var other = redactor.Redact("password=somethingElse123");
        var excerpt = redactor.RedactExcerpt(line[start..], excerpted);
        var repeat = redactor.Redact($"login {secret} failed");

        Assert.Equal("password=[SECRET-1]", other);
        Assert.Equal("[SECRET-2] tail", excerpt);
        Assert.Equal("login [SECRET-2] failed", repeat);
    }

    [Fact]
    public void ASecretFromAnotherLine_ClippedAtAnEdge_IsHidden()
    {
        var line = new string('a', 20) + " used Hunter2Secret here";
        var end = line.IndexOf("Secret", StringComparison.Ordinal) + 2;
        var excerpted = new Redactor(Settings).AnalyzeExcerpt(line, 0, end)!;
        var redactor = new Redactor(Settings);
        redactor.Collect("password=Hunter2Secret");

        var excerpt = redactor.RedactExcerpt(line[..end], excerpted);

        Assert.DoesNotContain("Hunter", excerpt, StringComparison.Ordinal);
        Assert.EndsWith("[SECRET-1]", excerpt, StringComparison.Ordinal);
    }
}
