using Harness.Core.Security;

namespace Harness.Core.Tests;

public sealed class SecretMaskerTests
{
    [Theory]
    [InlineData("key sk-ant-api03-ABCDEFGHIJKLMNOPQRSTUV end")]
    [InlineData("Authorization: Bearer abcdefghijklmnop.qrstu")]
    [InlineData("token=supersecretvalue123")]
    [InlineData("ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123")]
    public void KnownShapes_AreMasked(string text)
    {
        var masked = new SecretMasker().Apply(text);
        Assert.Contains(SecretMasker.Mask, masked);
        Assert.DoesNotContain("ABCDEFGHIJKLMNOP", masked);
        Assert.DoesNotContain("supersecretvalue", masked);
        Assert.DoesNotContain("abcdefghijklmnop", masked);
    }

    [Fact]
    public void RegisteredLiteral_IsMasked()
    {
        var m = new SecretMasker();
        m.Register("my-local-qwen-key-777");
        Assert.Equal("use *** now", m.Apply("use my-local-qwen-key-777 now"));
    }

    [Fact]
    public void SecretSplitBetweenChunks_NeverLeaks()
    {
        var m = new SecretMasker();
        m.Register("SPLIT-SECRET-0123456789");
        var stream = m.Stream();
        var output = "";
        foreach (var chunk in new[] { "line one\nprefix SPLIT-SEC", "RET-01234", "56789 suffix\n", new string('x', 300) + " tail" })
            output += stream.Push(chunk);
        output += stream.Flush();
        Assert.DoesNotContain("SPLIT-SECRET", output);
        Assert.DoesNotContain("0123456789", output);
        Assert.Contains("prefix ***", output);
        Assert.EndsWith(" tail", output);
    }

    [Fact]
    public void StreamingBuffer_IsBounded()
    {
        var stream = new SecretMasker().Stream();
        var released = stream.Push(new string('a', 70_000));
        Assert.True(released.Length > 0);
    }
}
