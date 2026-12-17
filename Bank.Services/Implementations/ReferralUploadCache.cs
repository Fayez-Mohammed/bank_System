using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Bank.Services.Implementations;

public sealed class ReferralUploadCacheOptions
{
    public int SizeLimitMB { get; set; } = 1024;
    public TimeSpan AbsoluteExpiration { get; set; } = TimeSpan.FromMinutes(30);
}

public sealed class ReferralUploadCache : IDisposable
{
    internal sealed record Upload(Guid UserId, string FileName, string Extension, byte[] Bytes);
    internal enum Claim { Acquired, Missing, Forbidden, InProgress }

    private readonly IMemoryCache _files;
    private readonly long _sizeLimit;
    private readonly TimeSpan _expiration;
    private readonly Dictionary<Guid, Guid> _inProgress = new();

    public ReferralUploadCache(IOptions<ReferralUploadCacheOptions> options)
    {
        _sizeLimit = Math.Max(0, options.Value.SizeLimitMB) * 1024L * 1024;
        _expiration = options.Value.AbsoluteExpiration;
        _files = new MemoryCache(new MemoryCacheOptions { SizeLimit = _sizeLimit });
    }

    // Account for the filename and entry overhead so tiny files also have a meaningful cost.
    private static long EntrySize(long length, string fileName) => length + 2L * fileName.Length + 512;

    internal bool CanStore(long length, string fileName) =>
        _expiration > TimeSpan.Zero && EntrySize(length, fileName) <= _sizeLimit;

    internal (Guid? UploadId, DateTime? ExpiresAt) TryStore(Upload upload)
    {
        var id = Guid.NewGuid();
        var expiresAt = DateTime.UtcNow.Add(_expiration);
        _files.Set(id, upload, new MemoryCacheEntryOptions
        {
            Size = EntrySize(upload.Bytes.LongLength, upload.FileName),
            AbsoluteExpiration = expiresAt
        });

        // MemoryCache.Set returns the supplied value even when capacity prevented admission.
        return _files.TryGetValue(id, out _) ? (id, expiresAt) : (null, null);
    }

    internal Claim TryClaim(Guid id, Guid userId, out Upload? upload)
    {
        // A running submission must remain visible even if the file expires or is evicted.
        // Only the lookup and claim are serialized. Parsing and database work run outside the lock.
        lock (_inProgress)
        {
            upload = null;
            if (_inProgress.TryGetValue(id, out var owner))
                return owner == userId ? Claim.InProgress : Claim.Forbidden;

            if (!_files.TryGetValue(id, out Upload? file) || file is null) return Claim.Missing;
            if (file.UserId != userId) return Claim.Forbidden;

            _inProgress.Add(id, userId);
            upload = file;
            return Claim.Acquired;
        }
    }

    internal void Remove(Guid id) => _files.Remove(id);

    internal void Release(Guid id)
    {
        lock (_inProgress) _inProgress.Remove(id);
    }

    public void Dispose() => _files.Dispose();
}
