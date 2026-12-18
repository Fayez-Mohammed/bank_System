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
    internal sealed record Upload(Guid UserId, string FileName, string Extension, byte[] Bytes, Reservation Capacity);
    internal enum Claim { Acquired, Missing, Forbidden, InProgress }

    private readonly IMemoryCache _files;
    private readonly long _sizeLimit;
    private readonly TimeSpan _expiration;
    private readonly Dictionary<Guid, Guid> _inProgress = new();
    private long _reservedBytes;

    // Inspection, the cache entry and a running submission share one byte budget.
    // Eviction only releases the cache's reference, even if parsing is still in progress.
    internal sealed class Reservation(ReferralUploadCache owner, long size) : IDisposable
    {
        private int _references = 1;
        internal long Size => size;

        internal void Retain()
        {
            lock (owner._inProgress) _references++;
        }

        public void Dispose()
        {
            lock (owner._inProgress)
            {
                if (--_references == 0) owner._reservedBytes -= size;
            }
        }
    }

    public ReferralUploadCache(IOptions<ReferralUploadCacheOptions> options)
    {
        _sizeLimit = Math.Max(0, options.Value.SizeLimitMB) * 1024L * 1024;
        _expiration = options.Value.AbsoluteExpiration;
        _files = new MemoryCache(new MemoryCacheOptions { SizeLimit = _sizeLimit });
    }

    // Account for the filename and entry overhead so tiny files also have a meaningful cost.
    private static long EntrySize(long length, string fileName) => length + 2L * fileName.Length + 512;

    internal Reservation? TryReserve(long length, string fileName)
    {
        var size = EntrySize(length, fileName);
        if (_expiration <= TimeSpan.Zero || size > _sizeLimit) return null;

        lock (_inProgress)
        {
            if (size <= _sizeLimit - _reservedBytes)
            {
                _reservedBytes += size;
                return new Reservation(this, size);
            }
        }
        // Even at capacity give MemoryCache a chance to run its normal expiration scan.
        _files.TryGetValue(Guid.Empty, out _);
        return null;
    }

    internal (Guid? UploadId, DateTime? ExpiresAt) TryStore(Upload upload)
    {
        var id = Guid.NewGuid();
        var expiresAt = DateTime.UtcNow.Add(_expiration);
        var options = new MemoryCacheEntryOptions
        {
            Size = upload.Capacity.Size,
            AbsoluteExpiration = expiresAt
        }.RegisterPostEvictionCallback(static (_, _, _, state) => ((Reservation)state!).Dispose(), upload.Capacity);

        upload.Capacity.Retain();
        try
        {
            _files.Set(id, upload, options);
        }
        catch
        {
            upload.Capacity.Dispose();
            throw;
        }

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

            file.Capacity.Retain();
            _inProgress.Add(id, userId);
            upload = file;
            return Claim.Acquired;
        }
    }

    internal void Remove(Guid id) => _files.Remove(id);

    internal void Release(Guid id, Upload upload)
    {
        lock (_inProgress) _inProgress.Remove(id);
        upload.Capacity.Dispose();
    }

    public void Dispose() => _files.Dispose();
}
