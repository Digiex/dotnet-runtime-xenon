// System.Security.Cryptography on the console, through the crypto shim over OpenSSL (src/mono/xsdk/build_openssl.sh):
// hashes, HMAC, AES and PBKDF2 against published answers, then RSA, ECDSA, ECDH, random bytes and self-signed
// certificates by round trip. Each check prints PASS or FAIL and why; Main returns how many failed. Run by
// tests/host.c built with HOST_CRYPTO (Work\mono10\Run-Smoke.ps1 -Crypto).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

public static class Crypto
{
    static int failed;

    static void Check(string name, Func<string> test)
    {
        string problem;
        var watch = Stopwatch.StartNew();
        try
        {
            problem = test();
        }
        catch (Exception e)
        {
            problem = e.ToString();
        }
        if (problem == null)
        {
            Console.WriteLine("PASS {0} ({1} ms)", name, watch.ElapsedMilliseconds);
        }
        else
        {
            failed++;
            Console.WriteLine("FAIL {0}: {1}", name, problem);
        }
    }

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    // Null when every pair matches, else the first that doesn't.
    static string Answers(params (string what, string actual, string expected)[] pairs)
    {
        foreach (var (what, actual, expected) in pairs)
        {
            if (actual != expected)
                return $"{what}: {actual}, expected {expected}";
        }
        return null;
    }

    public static int Main()
    {
        byte[] abc = Encoding.ASCII.GetBytes("abc");

        Check("hashes", () => Answers(
            ("MD5", Hex(MD5.HashData(abc)), "900150983cd24fb0d6963f7d28e17f72"),
            ("SHA-1", Hex(SHA1.HashData(abc)), "a9993e364706816aba3e25717850c26c9cd0d89d"),
            ("SHA-256", Hex(SHA256.HashData(abc)), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"),
            ("SHA-512", Hex(SHA512.HashData(abc)), "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a" +
                "2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"),
            // Incremental, over more than one block.
            ("SHA-256, incremental", Hex(Incremental()), Hex(SHA256.HashData(new byte[1000])))));

        Check("HMAC", () => Answers(
            // RFC 4231, test case 1.
            ("HMAC-SHA256", Hex(HMACSHA256.HashData(Bytes("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"),
                Encoding.ASCII.GetBytes("Hi There"))),
                "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7")));

        Check("AES", () =>
        {
            using var aes = Aes.Create();
            // FIPS-197, appendix C.1.
            aes.Key = Bytes("000102030405060708090a0b0c0d0e0f");
            string ecb = Hex(aes.EncryptEcb(Bytes("00112233445566778899aabbccddeeff"), PaddingMode.None));
            byte[] plain = Encoding.UTF8.GetBytes("A message longer than one AES block, padded by PKCS #7.");
            byte[] iv = RandomNumberGenerator.GetBytes(16);
            byte[] back = aes.DecryptCbc(aes.EncryptCbc(plain, iv), iv);
            return Answers(("AES-128 ECB", ecb, "69c4e0d86a7b0430d8cdb78070b4c55a"),
                ("AES-CBC round trip", Encoding.UTF8.GetString(back), Encoding.UTF8.GetString(plain)));
        });

        Check("AES-GCM", () =>
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] plain = Encoding.UTF8.GetBytes("sealed");
            byte[] cipher = new byte[plain.Length], tag = new byte[16], back = new byte[plain.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Encrypt(nonce, plain, cipher, tag, abc);
            gcm.Decrypt(nonce, cipher, tag, back, abc);
            string roundTrip = Encoding.UTF8.GetString(back);
            tag[0] ^= 1;
            try
            {
                gcm.Decrypt(nonce, cipher, tag, back, abc);
                return "a changed tag was accepted";
            }
            catch (AuthenticationTagMismatchException)
            {
            }
            return Answers(("round trip", roundTrip, "sealed"));
        });

        Check("PBKDF2", () => Answers(
            // RFC 6070, the first case.
            ("PBKDF2-SHA1", Hex(Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes("password"),
                Encoding.ASCII.GetBytes("salt"), 1, HashAlgorithmName.SHA1, 20)),
                "0c60c80f961f0e71f3a9b524af6012062fe037a6")));

        Check("random", () =>
        {
            byte[] first = RandomNumberGenerator.GetBytes(32), second = RandomNumberGenerator.GetBytes(32);
            Console.WriteLine("     {0}", Hex(first));
            // Xenia's XeCryptRandom gives the same byte every time, but OpenSSL's generator still varies its output.
            return first.AsSpan().SequenceEqual(second) ? "two draws were the same" : null;
        });

        Check("RSA", () =>
        {
            var watch = Stopwatch.StartNew();
            using var rsa = RSA.Create(2048);
            Console.WriteLine("     2048-bit key made in {0} ms", watch.ElapsedMilliseconds);
            byte[] signature = rsa.SignData(abc, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            if (!rsa.VerifyData(abc, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                return "PSS signature didn't verify";
            using var publicOnly = RSA.Create();
            publicOnly.ImportSubjectPublicKeyInfo(rsa.ExportSubjectPublicKeyInfo(), out _);
            byte[] sealedBytes = publicOnly.Encrypt(abc, RSAEncryptionPadding.OaepSHA256);
            return Answers(("OAEP round trip", Encoding.ASCII.GetString(rsa.Decrypt(sealedBytes, RSAEncryptionPadding.OaepSHA256)),
                "abc"));
        });

        Check("ECDSA and ECDH", () =>
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] signature = ecdsa.SignData(abc, HashAlgorithmName.SHA256);
            if (!ecdsa.VerifyData(abc, signature, HashAlgorithmName.SHA256))
                return "ECDSA signature didn't verify";
            using var alice = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var bob = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return Answers(("ECDH shared secret", Hex(alice.DeriveKeyMaterial(bob.PublicKey)),
                Hex(bob.DeriveKeyMaterial(alice.PublicKey))));
        });

        Check("certificates", () =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=xbox360.local", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
            using var reread = X509Certificate2.CreateFromPem(certificate.ExportCertificatePem());
            Console.WriteLine("     {0}, {1:yyyy-MM-dd} to {2:yyyy-MM-dd}, {3}", reread.Subject, reread.NotBefore,
                reread.NotAfter, reread.Thumbprint);
            using var withKey = reread.CopyWithPrivateKey(key);
            return Answers(("subject", reread.Subject, "CN=xbox360.local"),
                ("thumbprint", reread.Thumbprint, certificate.Thumbprint),
                ("has private key", withKey.HasPrivateKey.ToString(), "True"));
        });

        Console.WriteLine("Crypto: {0} failed", failed);
        return failed;
    }

    static byte[] Incremental()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < 10; i++)
            hash.AppendData(new byte[100]);
        return hash.GetHashAndReset();
    }
}
