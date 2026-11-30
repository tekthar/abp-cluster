using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AbpCluster.Backups;

/// <summary>
/// What an encrypted backup file starts with (eight ASCII characters), and what older ones may start with, read the
/// same: a host that encrypted backups before under its own name keeps reading them.
/// </summary>
public sealed record BackupCryptoFormat
{
    public const int MagicLength = 8;

    /// <summary><c>ABPCENC1</c>.</summary>
    public static readonly BackupCryptoFormat Default = new("ABPCENC1");

    public BackupCryptoFormat(string magic, params string[] former)
    {
        foreach (string m in former.Prepend(magic))
        {
            if (m.Length != MagicLength || m.Any(c => c is < '!' or > '~'))
            {
                throw new ArgumentException($"An encrypted backup's start is {MagicLength} printable ASCII characters, not \"{m}\".");
            }
        }

        Magic = magic;
        Former = former;
    }

    /// <summary>What a file this server writes starts with.</summary>
    public string Magic { get; }

    /// <summary>What a file written before may start with, read as well.</summary>
    public IReadOnlyList<string> Former { get; }

    internal byte[] MagicBytes => Encoding.ASCII.GetBytes(Magic);

    internal bool Reads(byte[] start) =>
        start.AsSpan().SequenceEqual(MagicBytes) || Former.Any(f => start.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(f)));
}

/// <summary>
/// A backup's files encrypted with the key a server is given (<c>Backup:EncryptionKey</c>, 32 bytes in base64):
/// AES-256-GCM in chunks of a mebibyte, so a dump of any size streams. The file starts with its format's eight
/// characters (<see cref="BackupCryptoFormat"/>); each chunk is whether it's the last (1 byte), its length (4 bytes,
/// big-endian), a random nonce (12), the ciphertext and the tag (16), authenticated with its number and that flag, so
/// chunks can't be dropped, reordered or cut off. Only the key decrypts it. No dependency beyond .NET's own.
/// </summary>
public static class BackupCrypto
{
    public const string Suffix = ".enc";
    private const int Chunk = 1 << 20;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    /// <summary>The key from its setting: null when unset, refused when it isn't 32 bytes in base64.</summary>
    /// <param name="value">The setting's value.</param>
    /// <param name="setting">The setting's name, for the refusal: <c>Backup:EncryptionKey</c>.</param>
    public static byte[]? KeyFrom(string? value, string setting = "Backup:EncryptionKey")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            byte[] key = Convert.FromBase64String(value.Trim());
            if (key.Length == 32)
            {
                return key;
            }
        }
        catch (FormatException)
        {
            // said below
        }

        throw new InvalidOperationException(setting + " is 32 bytes in base64 (make one with: openssl rand -base64 32).");
    }

    public static Task EncryptAsync(Stream input, Stream output, byte[] key, CancellationToken cancellationToken = default) =>
        EncryptAsync(input, output, key, BackupCryptoFormat.Default, cancellationToken);

    public static async Task EncryptAsync(Stream input, Stream output, byte[] key, BackupCryptoFormat format, CancellationToken cancellationToken = default)
    {
        using AesGcm aes = new(key, TagBytes);
        await output.WriteAsync(format.MagicBytes, cancellationToken);
        byte[] plain = new byte[Chunk];
        byte[] next = new byte[Chunk];
        int read = await FillAsync(input, plain, cancellationToken);
        long index = 0;
        while (true)
        {
            int ahead = read == Chunk ? await FillAsync(input, next, cancellationToken) : 0;
            bool last = read < Chunk || ahead == 0;
            byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] cipher = new byte[read];
            byte[] tag = new byte[TagBytes];
            aes.Encrypt(nonce, plain.AsSpan(0, read), cipher, tag, Associated(index, last));
            byte[] head = new byte[5];
            head[0] = last ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(1), read);
            await output.WriteAsync(head, cancellationToken);
            await output.WriteAsync(nonce, cancellationToken);
            await output.WriteAsync(cipher, cancellationToken);
            await output.WriteAsync(tag, cancellationToken);
            if (last)
            {
                return;
            }

            (plain, next, read) = (next, plain, ahead);
            index++;
        }
    }

    public static Task DecryptAsync(Stream input, Stream output, byte[] key, CancellationToken cancellationToken = default) =>
        DecryptAsync(input, output, key, BackupCryptoFormat.Default, cancellationToken);

    public static async Task DecryptAsync(Stream input, Stream output, byte[] key, BackupCryptoFormat format, CancellationToken cancellationToken = default)
    {
        using AesGcm aes = new(key, TagBytes);
        byte[] magic = new byte[BackupCryptoFormat.MagicLength];
        if (await FillAsync(input, magic, cancellationToken) != magic.Length || !format.Reads(magic))
        {
            throw new InvalidDataException("This isn't an encrypted backup file.");
        }

        byte[] header = new byte[1 + 4 + NonceBytes];
        for (long index = 0; ; index++)
        {
            if (await FillAsync(input, header, cancellationToken) != header.Length)
            {
                throw new InvalidDataException("The backup file is cut short: its last part is missing.");
            }

            bool last = header[0] == 1;
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (header[0] > 1 || length is < 0 or > Chunk)
            {
                throw new InvalidDataException("The backup file is damaged.");
            }

            byte[] cipher = new byte[length];
            byte[] tag = new byte[TagBytes];
            if (await FillAsync(input, cipher, cancellationToken) != length || await FillAsync(input, tag, cancellationToken) != TagBytes)
            {
                throw new InvalidDataException("The backup file is cut short.");
            }

            byte[] plain = new byte[length];
            try
            {
                aes.Decrypt(header.AsSpan(5), cipher, tag, plain, Associated(index, last));
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new InvalidDataException("The backup file is damaged, or the key isn't the one it was made with.");
            }

            await output.WriteAsync(plain, cancellationToken);
            if (last)
            {
                if (await input.ReadAsync(new byte[1], cancellationToken) != 0)
                {
                    throw new InvalidDataException("The backup file has more after its last part.");
                }

                return;
            }
        }
    }

    private static byte[] Associated(long index, bool last)
    {
        byte[] data = new byte[9];
        BinaryPrimitives.WriteInt64BigEndian(data, index);
        data[8] = last ? (byte)1 : (byte)0;
        return data;
    }

    private static async Task<int> FillAsync(Stream input, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length && await input.ReadAsync(buffer.AsMemory(total), cancellationToken) is var n and > 0)
        {
            total += n;
        }

        return total;
    }
}
