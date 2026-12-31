using System.Security.Cryptography;
using System.Text;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Cleaner.Desk;

public enum UpdateAnswer { UpToDate, Ready, NotAccepted }

/// <summary>
/// Only releases that Unhaunt's maker signed are installed. Without this, whoever holds the GitHub account, or only its
/// name, could have any program installed on this PC. The signature covers the version and the package's checksum and is
/// looked at before anything is downloaded, because Velopack would install a downloaded package at a later start.
/// </summary>
public static class Updates
{
    /// <summary>The signature travels in the release notes of the feed. tools/sign-release.py writes it.</summary>
    public const string Mark = "unhaunt-signature:";

    /// <summary>Whole packages only: a package put together from parts would not be the file that was signed.</summary>
    public static UpdateManager Manager(IUpdateSource source, IVelopackLocator? locator = null) =>
        new(source, new UpdateOptions { MaximumDeltasBeforeFallback = -1, AllowVersionDowngrade = false }, locator);

    public static byte[] Message(string version, string sha256) => Encoding.UTF8.GetBytes($"Unhaunt update\n{version}\n{sha256.ToUpperInvariant()}\n");

    public static bool Signed(VelopackAsset release, string appId, byte[] publicKey)
    {
        // The name decides where the download is written.
        if (release.FileName is not { } name || Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(release.PackageId, appId, StringComparison.OrdinalIgnoreCase) || release.Version is null) return false;
        if (release.SHA256 is not { Length: 64 } sum || !sum.All(char.IsAsciiHexDigit)) return false;
        var line = release.NotesMarkdown?.Split('\n').FirstOrDefault(l => l.StartsWith(Mark, StringComparison.Ordinal));
        if (line is null) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(Message(release.Version.ToString(), sum), Convert.FromBase64String(line[Mark.Length..].Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception x) when (x is FormatException or CryptographicException) { return false; }
    }

    /// <summary>Looks for a newer version and downloads it, if it is signed.</summary>
    public static async Task<(UpdateAnswer Answer, VelopackAsset? Release)> Fetch(UpdateManager manager, string packages, byte[] publicKey)
    {
        if (await manager.CheckForUpdatesAsync() is not { } update) return (UpdateAnswer.UpToDate, null);
        var release = update.TargetFullRelease;
        if (!Signed(release, manager.AppId!, publicKey)) return (UpdateAnswer.NotAccepted, null);
        await manager.DownloadUpdatesAsync(update);
        var file = Path.Combine(packages, release.FileName);
        bool same;
        using (var stream = File.OpenRead(file)) same = Convert.ToHexString(SHA256.HashData(stream)).Equals(release.SHA256, StringComparison.OrdinalIgnoreCase);
        if (same) return (UpdateAnswer.Ready, release);
        File.Delete(file);
        return (UpdateAnswer.NotAccepted, null);
    }
}
