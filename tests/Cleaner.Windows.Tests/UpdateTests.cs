using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Cleaner.Windows.Tests;

/// <summary>Only what the maker signed is installed, whoever else can put files on the download page.</summary>
public sealed class UpdateTests : IDisposable
{
    private const string App = "HappyGamerGoose.Unhaunt";
    private readonly TestArea _area = new();
    private readonly ECDsa _maker = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose() { _maker.Dispose(); _area.Dispose(); }

    private byte[] Public => _maker.ExportSubjectPublicKeyInfo();

    private static string Signature(ECDsa key, string version, string sha) =>
        Updates.Mark + Convert.ToBase64String(key.SignData(Updates.Message(version, sha), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    private static VelopackAsset Release(string version, string sha, string? notes, string name = "a-2.0.0-full.nupkg", string id = App) =>
        new() { PackageId = id, Version = SemanticVersion.Parse(version), Type = VelopackAssetType.Full, FileName = name, SHA256 = sha, NotesMarkdown = notes };

    [Fact]
    public void A_release_is_the_makers_only_with_a_signature_for_this_version_and_this_file()
    {
        var sha = new string('A', 64);
        var good = Signature(_maker, "2.0.0", sha);
        bool Is(VelopackAsset a) => Updates.Signed(a, App, Public);

        Assert.True(Is(Release("2.0.0", sha, good)));
        Assert.True(Is(Release("2.0.0", sha.ToLowerInvariant(), "What is new\n" + good + "\n")));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var bad in new[]
        {
            Release("2.0.0", sha, null), Release("2.0.0", sha, ""), Release("2.0.0", sha, Updates.Mark), Release("2.0.0", sha, Updates.Mark + "not base64!"), Release("2.0.0", sha, Updates.Mark + "AAAA"),
            Release("2.0.0", sha, Signature(other, "2.0.0", sha)),
            Release("3.0.0", sha, good), // an old signed package offered as a newer one
            Release("2.0.0", new string('B', 64), good), // another file
            Release("2.0.0", "", good), Release("2.0.0", sha, good, id: "Somebody.Else"),
            Release("2.0.0", sha, good, name: @"..\current\evil.nupkg"), Release("2.0.0", sha, good, name: "../a.nupkg"), Release("2.0.0", sha, good, name: @"C:\a.nupkg"), Release("2.0.0", sha, good, name: "a.exe"), Release("2.0.0", sha, good, name: "a.nupkg:stream"),
        }) Assert.False(Is(bad), $"{bad.FileName} {bad.Version} {bad.NotesMarkdown}");
    }

    /// <summary>A signature made with the same command as tools/sign-release.py, with a key that was thrown away.</summary>
    [Fact]
    public void The_release_script_and_the_app_mean_the_same_signature()
    {
        var key = Convert.FromBase64String("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE6pTpt6G5J4VTsAGmzcnQChcPjrxpunGEUqk6LsdW0YSrG//Wt2J5pZEj2IRKm12IV8YtA5u52WYOW0rMexEqqg==");
        var sha = new string('A', 64);
        var notes = Updates.Mark + "MEQCIG8T+qzRuasXxDEt/KqPta620sV01UVYKUvXFkZqcUtRAiAVK+6mdGJF8kIGMswatjzPWrtWzWfxDCRaXDCFngoQrQ==";
        Assert.True(Updates.Signed(Release("9.9.0", sha, notes), App, key));
    }

    /// <summary>The real update library against a download page in a folder.</summary>
    [Fact]
    public async Task Nothing_unsigned_is_ever_downloaded()
    {
        var (page, packages) = (_area.At("page"), _area.At(@"installed\packages"));
        Directory.CreateDirectory(page);
        Directory.CreateDirectory(packages);
        const string name = App + "-2.0.0-full.nupkg";
        var package = Path.Combine(page, name);
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }
            Entry(App + ".nuspec", $"<?xml version=\"1.0\"?><package><metadata><id>{App}</id><version>2.0.0</version><mainExe>Unhaunt.exe</mainExe></metadata></package>");
            Entry("lib/app/Squirrel.exe", "not a program");
            Entry("lib/app/Unhaunt.exe", "not a program");
        }
        var bytes = File.ReadAllBytes(package);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        void Offer(string? notes) => File.WriteAllText(Path.Combine(page, "releases.win.json"), JsonSerializer.Serialize(new
        {
            Assets = new[] { new { PackageId = App, Version = "2.0.0", Type = "Full", FileName = name, SHA1 = Convert.ToHexString(SHA1.HashData(bytes)), SHA256 = sha, Size = bytes.Length, NotesMarkdown = notes } },
        }));
        async Task<UpdateAnswer> Ask()
        {
            var locator = new TestVelopackLocator(App, "1.0.0", packages, _area.At(@"installed\current"), _area.At("installed"), _area.At(@"installed\Update.exe"), "win", null!, null!, Environment.ProcessPath!);
            var (answer, release) = await Updates.Fetch(Updates.Manager(new SimpleFileSource(new DirectoryInfo(page)), locator), packages, Public);
            Assert.Equal(answer == UpdateAnswer.Ready, release is not null);
            return answer;
        }
        var downloaded = Path.Combine(packages, name);

        foreach (var notes in new[] { null, "Version 2.0", Signature(_maker, "2.0.0", new string('0', 64)) })
        {
            Offer(notes);
            Assert.Equal(UpdateAnswer.NotAccepted, await Ask());
            Assert.Empty(Directory.GetFiles(packages, "*.nupkg"));
        }
        Offer(Signature(_maker, "2.0.0", sha));
        Assert.Equal(UpdateAnswer.Ready, await Ask());
        Assert.Equal(bytes, File.ReadAllBytes(downloaded));
    }
}
