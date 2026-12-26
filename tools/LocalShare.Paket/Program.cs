// Alat za izdavanje. Ne ide korisnicima.
//   LocalShare.Paket kljuc <privatni.pem>                                  napravi ključ i ispiše javni
//   LocalShare.Paket slozi <privatni.pem> <cilj> <verzija> <rid=datoteka>…  složi i potpiše paket
using System.Security.Cryptography;
using LocalShare.Core;

switch (args)
{
    case ["kljuc", var file]:
        if (File.Exists(file)) throw new IOException($"Ključ već postoji: {file}. Novi bi onemogućio nadogradnju postojećih instalacija.");
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
            Console.WriteLine(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
        }
        return 0;
    case ["slozi", var keyFile, var target, var version, .. var parts] when parts.Length > 0:
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(File.ReadAllText(keyFile));
            UpdatePackage.Create(target, Version.Parse(version), [.. parts.Select(p => p.Split('=', 2)).Select(p => (p[0], p[1]))], key);
        }
        UpdatePackage.Open(target); // javni ključ u programu mora odgovarati ovom privatnom
        Console.WriteLine($"{target}: verzija {version}, potpis u redu");
        return 0;
    default:
        Console.Error.WriteLine("Upotreba: kljuc <pem> | slozi <pem> <cilj> <verzija> <rid=datoteka>…");
        return 2;
}
