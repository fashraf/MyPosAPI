using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PosApi.Features.Backups;

/// <summary>
/// Encrypts a backup file with a passphrase only the owner keeps (AES-256-GCM in 1 MiB chunks, key from PBKDF2-SHA256,
/// 200 000 rounds). A copy that leaks from a bucket reveals nothing; a cut or changed file is refused on restore.
/// Format "NZBK" v1: header [magic 4][version 1][salt 16][nonce prefix 8][chunk size 4], then per chunk
/// [plain length 4][cipher][tag 16]; nonce = prefix + chunk number; the chunk's AAD = header + chunk number + last flag.
/// tools/backup-decrypt.py reads the same format with nothing but the passphrase.
/// </summary>
public static class BackupCrypto
{
    public const string Extension = ".nzbk";
    private static readonly byte[] Magic = "NZBK"u8.ToArray();
    private const int ChunkSize = 1 << 20;
    private const int Rounds = 200_000;

    public static async Task EncryptAsync(string plainFile, string outFile, string passphrase, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var prefix = RandomNumberGenerator.GetBytes(8);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Rounds, HashAlgorithmName.SHA256, 32);
        var header = new byte[33];
        Magic.CopyTo(header, 0); header[4] = 1; salt.CopyTo(header, 5); prefix.CopyTo(header, 21);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(29), ChunkSize);

        using var gcm = new AesGcm(key, 16);
        await using var src = File.OpenRead(plainFile);
        await using var dst = File.Create(outFile);
        await dst.WriteAsync(header, ct);
        var plain = new byte[ChunkSize]; var cipher = new byte[ChunkSize]; var tag = new byte[16]; var len = new byte[4];
        uint n = 0;
        var read = await Fill(src, plain, ct);
        while (true)
        {
            var next = new byte[ChunkSize];
            var nextRead = read == ChunkSize ? await Fill(src, next, ct) : 0;
            var last = nextRead == 0;
            gcm.Encrypt(Nonce(prefix, n), plain.AsSpan(0, read), cipher.AsSpan(0, read), tag, Aad(header, n, last));
            BinaryPrimitives.WriteInt32BigEndian(len, read);
            await dst.WriteAsync(len, ct); await dst.WriteAsync(cipher.AsMemory(0, read), ct); await dst.WriteAsync(tag, ct);
            if (last) break;
            plain = next; read = nextRead; n++;
        }
    }

    public static async Task DecryptAsync(string encFile, string outFile, string passphrase, CancellationToken ct)
    {
        await using var src = File.OpenRead(encFile);
        var header = new byte[33];
        if (await Fill(src, header, ct) != 33 || !header.AsSpan(0, 4).SequenceEqual(Magic) || header[4] != 1)
            throw new BackupException("This is not a Nazad encrypted backup (NZBK v1).");
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), header.AsSpan(5, 16).ToArray(), Rounds, HashAlgorithmName.SHA256, 32);
        var prefix = header.AsSpan(21, 8).ToArray();
        var size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(29));
        using var gcm = new AesGcm(key, 16);
        await using var dst = File.Create(outFile);
        var len = new byte[4]; var tag = new byte[16]; var cipher = new byte[size]; var plain = new byte[size];
        uint n = 0;
        while (true)
        {
            if (await Fill(src, len, ct) != 4) throw new BackupException("The backup file is cut short.");
            var count = BinaryPrimitives.ReadInt32BigEndian(len);
            if (count < 0 || count > size || await Fill(src, cipher.AsMemory(0, count), ct) != count || await Fill(src, tag, ct) != 16)
                throw new BackupException("The backup file is cut short.");
            var last = src.Position == src.Length;
            try { gcm.Decrypt(Nonce(prefix, n), cipher.AsSpan(0, count), tag, plain.AsSpan(0, count), Aad(header, n, last)); }
            catch (CryptographicException) { throw new BackupException("Wrong passphrase, or the backup file was changed."); }
            await dst.WriteAsync(plain.AsMemory(0, count), ct);
            if (last) break;
            n++;
        }
    }

    /// <summary>A short label that shows which passphrase was used, without revealing it.</summary>
    public static string Fingerprint(string passphrase) =>
        Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), "nazad-backup-fingerprint"u8.ToArray(), Rounds, HashAlgorithmName.SHA256, 4)).ToLowerInvariant();

    private static byte[] Nonce(byte[] prefix, uint n)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), n);
        return nonce;
    }

    private static byte[] Aad(byte[] header, uint n, bool last)
    {
        var aad = new byte[header.Length + 5];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteUInt32BigEndian(aad.AsSpan(header.Length), n);
        aad[^1] = last ? (byte)1 : (byte)0;
        return aad;
    }

    private static async Task<int> Fill(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        var total = 0;
        while (total < buf.Length)
        {
            var r = await s.ReadAsync(buf[total..], ct);
            if (r == 0) break;
            total += r;
        }
        return total;
    }
    private static Task<int> Fill(Stream s, byte[] buf, CancellationToken ct) => Fill(s, buf.AsMemory(), ct);
}
