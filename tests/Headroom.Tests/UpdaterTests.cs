using Headroom.Core.Update;

namespace Headroom.Tests;

public class UpdaterTests
{
    private static GitHubRelease Release(string tag, bool withAssets = true, bool pre = false, bool draft = false) => new(
        tag, tag, "Notes", "https://example.invalid/r", draft, pre, null,
        withAssets
            ? [new ReleaseAsset("Headroom.exe", "https://example.invalid/exe", 100), new ReleaseAsset("Headroom.exe.sha256", "https://example.invalid/sum", 64)]
            : [new ReleaseAsset("source.zip", "https://example.invalid/zip", 1)]);

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2")]
    [InlineData("V2.0.0-beta.1", "2.0.0")]
    [InlineData("v3", "3.0")]
    public void Parses_tags(string tag, string expected) => Assert.Equal(Version.Parse(expected), Updater.ParseVersion(tag));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData(null)]
    public void Rejects_non_versions(string? tag) => Assert.Null(Updater.ParseVersion(tag));

    [Fact]
    public void Newer_release_with_assets_is_offered()
    {
        var r = Updater.Evaluate(Release("v1.1.0"), new Version(1, 0, 0, 0));
        Assert.Equal(UpdateCheckOutcome.Available, r.Outcome);
        Assert.Equal(new Version(1, 1, 0), r.Update!.Version);
        Assert.Equal("Headroom.exe", r.Update.Exe.Name);
    }

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("v1.0")]
    [InlineData("v0.9.9")]
    public void Same_or_older_is_up_to_date(string tag)
        => Assert.Equal(UpdateCheckOutcome.UpToDate, Updater.Evaluate(Release(tag), new Version(1, 0, 0, 0)).Outcome);

    [Fact]
    public void Prerelease_and_draft_are_ignored()
    {
        Assert.Equal(UpdateCheckOutcome.UpToDate, Updater.Evaluate(Release("v9.0.0", pre: true), new Version(1, 0)).Outcome);
        Assert.Equal(UpdateCheckOutcome.UpToDate, Updater.Evaluate(Release("v9.0.0", draft: true), new Version(1, 0)).Outcome);
    }

    [Fact]
    public void Release_without_exe_or_checksum_is_not_installable()
        => Assert.Equal(UpdateCheckOutcome.NoUsableAsset, Updater.Evaluate(Release("v2.0.0", withAssets: false), new Version(1, 0)).Outcome);

    [Theory]
    [InlineData("ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef0123456789", true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789  Headroom.exe\n", true)]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789 *Headroom.exe", true)]
    [InlineData("not a hash", false)]
    [InlineData("abc", false)]
    public void Parses_checksum_files(string text, bool ok)
    {
        var h = Updater.ParseChecksum(text);
        Assert.Equal(ok, h != null);
        if (ok) Assert.Equal(h, h!.ToLowerInvariant());
    }

    [Fact]
    public void Swap_replaces_and_keeps_old_until_cleanup()
    {
        var dir = Directory.CreateTempSubdirectory("hr-swap-").FullName;
        try
        {
            var cur = Path.Combine(dir, "Headroom.exe");
            var neu = Path.Combine(dir, "new.exe");
            File.WriteAllText(cur, "old");
            File.WriteAllText(neu, "new");

            Updater.Swap(cur, neu);
            Assert.Equal("new", File.ReadAllText(cur));
            Assert.Equal("old", File.ReadAllText(cur + ".old"));
            Assert.False(File.Exists(neu));

            Updater.CleanupOld(cur);
            Assert.False(File.Exists(cur + ".old"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Swap_puts_the_original_back_if_the_new_file_is_missing()
    {
        var dir = Directory.CreateTempSubdirectory("hr-swap-").FullName;
        try
        {
            var cur = Path.Combine(dir, "Headroom.exe");
            File.WriteAllText(cur, "old");
            Assert.ThrowsAny<IOException>(() => Updater.Swap(cur, Path.Combine(dir, "missing.exe")));
            Assert.Equal("old", File.ReadAllText(cur));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Sha256_matches_known_value()
    {
        var f = Path.GetTempFileName();
        try
        {
            File.WriteAllText(f, "abc");
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Updater.Sha256Of(f));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Release_notes_render_as_plain_text()
        => Assert.Equal("Title\n\nGet Headroom.exe now.\n• one\n• see docs",
            Updater.PlainText("## Title\r\n\r\n**Get `Headroom.exe` now.**\n- one\n* see [docs](https://example.invalid)"));
}
