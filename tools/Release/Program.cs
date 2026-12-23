// Ключ выпусков и подпись файла программы.
//   keygen ФАЙЛ              создаёт закрытый ключ и печатает открытый
//   sign EXE ПАПКА           подписывает; ключ берётся из SNOWDEPOT_RELEASE_KEY (Base64, PKCS#8)
using System.Diagnostics;
using System.Security.Cryptography;
using SnowDepot;

switch (args)
{
    case ["keygen", var file]:
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            stream.Write(System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(key.ExportPkcs8PrivateKey())));
        Console.WriteLine(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        return 0;
    }
    case ["sign", var exe, var folder]:
    {
        var secret = Environment.GetEnvironmentVariable("SNOWDEPOT_RELEASE_KEY");
        if (string.IsNullOrWhiteSpace(secret))
        {
            Console.Error.WriteLine("Не задан SNOWDEPOT_RELEASE_KEY.");
            return 1;
        }
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(secret.Trim()), out _);
        var version = FileVersionInfo.GetVersionInfo(exe).FileVersion!;
        var manifest = ReleaseManifest.Sign(version, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))), key);
        // Подпись другим ключом установленные программы не примут, поэтому проверка сразу.
        ReleaseManifest.Verify(manifest.ToJson(), ReleaseManifest.PublicKey);
        Directory.CreateDirectory(folder);
        File.Copy(exe, Path.Combine(folder, UpdateService.ExeName), true);
        File.WriteAllText(Path.Combine(folder, "release.json"), manifest.ToJson());
        Console.WriteLine($"Подписана версия {version}.");
        return 0;
    }
    default:
        Console.Error.WriteLine("Использование: keygen ФАЙЛ | sign EXE ПАПКА");
        return 1;
}
