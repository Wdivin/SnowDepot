using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SnowDepot;

/// <summary>Подписанное описание выпуска: версия и SHA-256 файла программы.</summary>
public sealed record ReleaseManifest(string Version, string Hash, string Signature)
{
    /// <summary>Открытый ключ выпусков. Закрытый хранится вне репозитория.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAELlvp0Q4J75mUSPvAuww/cn+aVg1WNXYTQkLMxSz2n8EC0HTgZ/KLjJfskAyMR9zXmZVwogJvs/1p8hucgGQEwA==";

    // Название программы в подписи не даёт использовать манифест другого приложения.
    static byte[] Payload(string version, string hash) => Encoding.UTF8.GetBytes($"SnowDepot|{version}|{hash}");

    public static ReleaseManifest Sign(string version, string hash, ECDsa key) =>
        new(version, hash, Convert.ToBase64String(key.SignData(Payload(version, hash), HashAlgorithmName.SHA256)));

    public string ToJson() => JsonSerializer.Serialize(this, Settings.Json);

    public static ReleaseManifest Verify(string json, string publicKey)
    {
        ReleaseManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<ReleaseManifest>(json); }
        catch (JsonException ex) { throw new InvalidDataException("Некорректное описание выпуска.", ex); }
        if (manifest?.Version is null || manifest.Hash is null || manifest.Signature is null ||
            !System.Version.TryParse(manifest.Version, out var version) || version.Revision < 0 ||
            version.ToString() != manifest.Version || manifest.Hash.Length != 64)
            throw new InvalidDataException("Некорректное описание выпуска.");

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        var signature = new byte[256];
        if (!Convert.TryFromBase64String(manifest.Signature, signature, out var length) ||
            !key.VerifyData(Payload(manifest.Version, manifest.Hash), signature.AsSpan(0, length), HashAlgorithmName.SHA256))
            throw new InvalidDataException("Неизвестная подпись обновления.");
        return manifest;
    }
}
