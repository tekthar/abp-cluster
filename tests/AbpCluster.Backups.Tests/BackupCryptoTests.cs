using System.Security.Cryptography;
using AbpCluster.Backups;

namespace AbpCluster.Backups.Tests;

/// <summary>
/// Backups encrypted: what the key encrypts it decrypts, whatever the size; a file from before a host's own format is
/// read too; a wrong key, a changed byte, a part dropped or the end cut off are refused, never read as a shorter backup.
/// </summary>
public class BackupCryptoTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    [InlineData(1 << 20)]
    [InlineData((3 << 20) + 5)]
    public async Task What_the_key_encrypts_it_decrypts(int size)
    {
        byte[] plain = RandomNumberGenerator.GetBytes(size);
        byte[] sealed_ = await EncryptAsync(plain, BackupCryptoFormat.Default);
        Assert.True(sealed_.AsSpan(0, 8).SequenceEqual("ABPCENC1"u8));
        Assert.Equal(plain, await DecryptAsync(sealed_, Key, BackupCryptoFormat.Default));
    }

    [Fact]
    public async Task A_hosts_own_format_writes_its_start_and_reads_its_former_ones()
    {
        BackupCryptoFormat host = new("HOSTENC2", "HOSTENC1");
        byte[] plain = RandomNumberGenerator.GetBytes(1000);
        byte[] sealed_ = await EncryptAsync(plain, host);
        Assert.True(sealed_.AsSpan(0, 8).SequenceEqual("HOSTENC2"u8));
        Assert.Equal(plain, await DecryptAsync(sealed_, Key, host));

        "HOSTENC1"u8.CopyTo(sealed_);
        Assert.Equal(plain, await DecryptAsync(sealed_, Key, host));

        // Another format's file isn't one of these.
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(sealed_, Key, BackupCryptoFormat.Default));
        "NOTENC01"u8.CopyTo(sealed_);
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(sealed_, Key, host));
        Assert.Throws<ArgumentException>(() => new BackupCryptoFormat("SHORT"));
    }

    [Fact]
    public async Task A_wrong_key_a_changed_byte_a_dropped_part_or_a_cut_end_is_refused()
    {
        byte[] sealed_ = await EncryptAsync(RandomNumberGenerator.GetBytes((2 << 20) + 100), BackupCryptoFormat.Default);
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(sealed_, RandomNumberGenerator.GetBytes(32), BackupCryptoFormat.Default));

        byte[] changed = (byte[])sealed_.Clone();
        changed[100] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(changed, Key, BackupCryptoFormat.Default));

        // A part is 1 + 4 + 12 bytes of header, a mebibyte, and a 16-byte tag; the first one gone, the second is read as first.
        int part = 1 + 4 + 12 + (1 << 20) + 16;
        byte[] dropped = [.. sealed_.AsSpan(0, 8), .. sealed_.AsSpan(8 + part)];
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(dropped, Key, BackupCryptoFormat.Default));

        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptAsync(sealed_[..(8 + (2 * part))], Key, BackupCryptoFormat.Default));
    }

    [Fact]
    public void The_key_is_32_bytes_in_base64()
    {
        Assert.Null(BackupCrypto.KeyFrom(null));
        Assert.Equal(32, BackupCrypto.KeyFrom(Convert.ToBase64String(Key))!.Length);
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => BackupCrypto.KeyFrom("too short", "Saving:Key"));
        Assert.Equal("Saving:Key is 32 bytes in base64 (make one with: openssl rand -base64 32).", refused.Message);
    }

    private static async Task<byte[]> EncryptAsync(byte[] plain, BackupCryptoFormat format)
    {
        using MemoryStream output = new();
        await BackupCrypto.EncryptAsync(new MemoryStream(plain), output, Key, format);
        return output.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(byte[] sealed_, byte[] key, BackupCryptoFormat format)
    {
        using MemoryStream output = new();
        await BackupCrypto.DecryptAsync(new MemoryStream(sealed_), output, key, format);
        return output.ToArray();
    }
}
