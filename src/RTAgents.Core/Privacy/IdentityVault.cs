using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RTAgents.Core.Privacy;

/// <summary>
/// Real patient identifiers. Exists only on the TPS side (ESAPI gateway, review UI, Eclipse write-back);
/// never placed in <see cref="Domain.CaseInfo"/>, tool results, prompts, logs or <c>runs/</c>.
/// </summary>
public sealed record PatientIdentity(string Mrn, string? FirstName = null, string? LastName = null, DateOnly? DateOfBirth = null);

/// <summary>
/// One vault row. <see cref="DateShiftDays"/> is a per-patient random offset: shift every date sent to agents
/// by it so intervals stay correct but real dates never leave the vault.
/// </summary>
public sealed record VaultEntry(string Pseudonym, PatientIdentity Identity, int DateShiftDays, DateTimeOffset CreatedUtc);

/// <summary>Maps real patients to random pseudonyms (e.g. <c>RT-7F3K9QW2MD</c>) and back.</summary>
public interface IIdentityVault
{
    /// <summary>Returns the existing pseudonym for this MRN, or creates one.</summary>
    Task<VaultEntry> GetOrCreateAsync(PatientIdentity identity, CancellationToken ct = default);

    /// <summary>Re-identification. Call only from local, access-controlled code (review UI, Eclipse write-back).</summary>
    Task<VaultEntry?> ResolveAsync(string pseudonym, CancellationToken ct = default);
}

public static class Pseudonyms
{
    // Crockford base32: no I, L, O, U, so pseudonyms are unambiguous to read aloud.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>
    /// 10 random base32 chars = 50 bits. Random rather than a hash of the MRN: MRNs are short enough
    /// that any unkeyed hash can be reversed by trying every MRN.
    /// </summary>
    public static string New()
    {
        Span<char> chars = stackalloc char[10];
        for (int i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return "RT-" + new string(chars);
    }

    public static DateOnly Shift(DateOnly date, VaultEntry entry) => date.AddDays(entry.DateShiftDays);

    internal static string NormalizeMrn(string mrn) => mrn.Trim();
}

/// <summary>In-memory vault, for tests and single-process demos. Mapping is lost when the process exits.</summary>
public sealed class InMemoryIdentityVault : IIdentityVault
{
    private readonly object _gate = new();
    private readonly Dictionary<string, VaultEntry> _byMrn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VaultEntry> _byPseudonym = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryIdentityVault(IEnumerable<VaultEntry>? entries = null)
    {
        foreach (var e in entries ?? []) Add(e);
    }

    internal IReadOnlyCollection<VaultEntry> Entries { get { lock (_gate) return _byMrn.Values.ToList(); } }

    public Task<VaultEntry> GetOrCreateAsync(PatientIdentity identity, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.Mrn);
        lock (_gate)
        {
            var mrn = Pseudonyms.NormalizeMrn(identity.Mrn);
            if (_byMrn.TryGetValue(mrn, out var existing)) return Task.FromResult(existing);
            string p;
            do p = Pseudonyms.New(); while (_byPseudonym.ContainsKey(p));
            var entry = new VaultEntry(p, identity with { Mrn = mrn }, RandomShiftDays(), DateTimeOffset.UtcNow);
            Add(entry);
            return Task.FromResult(entry);
        }
    }

    public Task<VaultEntry?> ResolveAsync(string pseudonym, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_byPseudonym.GetValueOrDefault(pseudonym.Trim()));
    }

    private void Add(VaultEntry e)
    {
        _byMrn[e.Identity.Mrn] = e;
        _byPseudonym[e.Pseudonym] = e;
    }

    // ±1..365 days, never 0.
    private static int RandomShiftDays() => (RandomNumberGenerator.GetInt32(2) == 0 ? -1 : 1) * RandomNumberGenerator.GetInt32(1, 366);
}

/// <summary>
/// Vault persisted as one AES-256-GCM encrypted file. The 32-byte key must be stored apart from the file:
/// on the Eclipse workstation, Windows DPAPI / Credential Manager; elsewhere, an OS keychain or the
/// <c>RTAGENTS_VAULT_KEY</c> environment variable (base64) — see <see cref="KeyFromEnvironment"/>.
/// Keep the file out of git, <c>runs/</c> and anything synced to the cloud.
/// </summary>
public sealed class EncryptedFileIdentityVault : IIdentityVault
{
    private const int NonceSize = 12, TagSize = 16;
    private static readonly byte[] Magic = "RTV1"u8.ToArray();

    private readonly string _path;
    private readonly byte[] _key;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private InMemoryIdentityVault? _cache;

    public EncryptedFileIdentityVault(string path, byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("Vault key must be 32 bytes (AES-256).", nameof(key));
        _path = path;
        _key = key.ToArray();
    }

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    public static byte[] KeyFromEnvironment(string variable = "RTAGENTS_VAULT_KEY") =>
        Convert.FromBase64String(Environment.GetEnvironmentVariable(variable)
            ?? throw new InvalidOperationException($"{variable} is not set (base64 of a 32-byte key)."));

    public async Task<VaultEntry> GetOrCreateAsync(PatientIdentity identity, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var vault = await LoadAsync(ct);
            var before = vault.Entries.Count;
            var entry = await vault.GetOrCreateAsync(identity, ct);
            if (vault.Entries.Count != before) await SaveAsync(vault, ct);
            return entry;
        }
        finally { _lock.Release(); }
    }

    public async Task<VaultEntry?> ResolveAsync(string pseudonym, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return await (await LoadAsync(ct)).ResolveAsync(pseudonym, ct); }
        finally { _lock.Release(); }
    }

    private async Task<InMemoryIdentityVault> LoadAsync(CancellationToken ct)
    {
        if (_cache is not null) return _cache;
        if (!File.Exists(_path)) return _cache = new InMemoryIdentityVault();

        var blob = await File.ReadAllBytesAsync(_path, ct);
        if (blob.Length < Magic.Length + NonceSize + TagSize || !blob.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Not an RTAgents identity vault file.");
        var nonce = blob.AsSpan(Magic.Length, NonceSize);
        var tag = blob.AsSpan(Magic.Length + NonceSize, TagSize);
        var cipher = blob.AsSpan(Magic.Length + NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, Magic);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("Identity vault could not be decrypted (wrong key or tampered file).", ex);
        }
        var entries = JsonSerializer.Deserialize<List<VaultEntry>>(plain, RtJson.Compact) ?? [];
        CryptographicOperations.ZeroMemory(plain);
        return _cache = new InMemoryIdentityVault(entries);
    }

    private async Task SaveAsync(InMemoryIdentityVault vault, CancellationToken ct)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(vault.Entries.ToList(), RtJson.Compact);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(_key, TagSize)) aes.Encrypt(nonce, plain, cipher, tag, Magic);
        CryptographicOperations.ZeroMemory(plain);

        var dir = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllBytesAsync(tmp, [.. Magic, .. nonce, .. tag, .. cipher], ct);
        File.Move(tmp, _path, overwrite: true); // atomic replace: a crash never leaves a half-written vault
    }
}
