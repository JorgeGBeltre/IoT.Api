using System.Text.Json;
using IoT.Application.Common.Interfaces;
using StackExchange.Redis;
using DomainGeoPosition = IoT.Domain.ValueObjects.GeoPosition;

namespace IoT.Infrastructure.Redis;

public sealed class RedisStateService : IRedisStateService
{
    private readonly IConnectionMultiplexer _redis;
    private readonly IDatabase _db;

    public RedisStateService(IConnectionMultiplexer redis)
    {
        _redis = redis;
        _db = redis.GetDatabase();
    }

    public async Task<bool> TryUpdateLatestPositionAsync(
        Guid tenantId,
        Guid deviceId,
        string deviceIdentifier,
        DomainGeoPosition position,
        DateTime recordedAt,
        CancellationToken cancellationToken = default)
    {
        string key = $"gps:tenant:{tenantId}:unit:{deviceId}:latest";

        var existingJson = await _db.StringGetAsync(key);
        long version = 1;

        if (existingJson.HasValue)
        {
            try
            {
                var existing = JsonSerializer.Deserialize<LivePositionSnapshot>(existingJson.ToString());
                if (existing != null)
                {
                    // Out-of-order check: if incoming packet is older, do NOT overwrite latest position in Redis
                    if (recordedAt < existing.RecordedAt)
                    {
                        return false;
                    }
                    version = existing.Version + 1;
                }
            }
            catch
            {
                // Fallback on corrupt JSON
            }
        }

        var newState = new LivePositionSnapshot
        {
            DeviceId = deviceId,
            DeviceIdentifier = deviceIdentifier,
            Latitude = position.Latitude,
            Longitude = position.Longitude,
            SpeedKph = position.SpeedKph,
            Heading = position.Heading,
            RecordedAt = recordedAt,
            ReceivedAt = DateTime.UtcNow,
            Version = version
        };

        string serialized = JsonSerializer.Serialize(newState);
        await _db.StringSetAsync(key, serialized);

        string setKey = $"gps:tenant:{tenantId}:units";
        await _db.SetAddAsync(setKey, deviceId.ToString());

        return true;
    }

    public async Task<LivePositionSnapshot?> GetLatestPositionAsync(Guid tenantId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        string key = $"gps:tenant:{tenantId}:unit:{deviceId}:latest";
        var val = await _db.StringGetAsync(key);
        if (!val.HasValue) return null;

        return JsonSerializer.Deserialize<LivePositionSnapshot>(val.ToString());
    }

    public async Task<IReadOnlyList<LivePositionSnapshot>> GetFleetSnapshotAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        string setKey = $"gps:tenant:{tenantId}:units";
        var members = await _db.SetMembersAsync(setKey);

        if (members == null || members.Length == 0)
            return [];

        var list = new List<LivePositionSnapshot>(members.Length);
        foreach (var m in members)
        {
            if (Guid.TryParse(m.ToString(), out var devId))
            {
                var pos = await GetLatestPositionAsync(tenantId, devId, cancellationToken);
                if (pos != null)
                    list.Add(pos);
            }
        }

        return list;
    }

    private const string MonotonicStateVersionLua = """
        local cur = tonumber(redis.call('GET', KEYS[1]))
        local incoming = tonumber(ARGV[1])
        if cur ~= nil and incoming < cur then
            return 1
        end
        redis.call('SET', KEYS[1], tostring(incoming), 'EX', 2592000)
        return 0
        """;

    public async Task<bool> IsDuplicateMessageAsync(string deviceIdentifier, DateTime recordedAt, string payloadHash, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        string key = $"idempotency:{deviceIdentifier}:{recordedAt.Ticks}:{payloadHash}";
        bool wasSet = await _db.StringSetAsync(key, "1", ttl, When.NotExists);
        return !wasSet;
    }

    public async Task<bool> IsStaleDeviceStateVersionAsync(Guid tenantId, Guid deviceId, long stateVersion, CancellationToken cancellationToken = default)
    {
        if (stateVersion <= 0)
        {
            return false;
        }

        string key = $"statever:tenant:{tenantId}:unit:{deviceId}";
        try
        {
            var res = await _db.ScriptEvaluateAsync(
                MonotonicStateVersionLua,
                new RedisKey[] { key },
                new RedisValue[] { stateVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) });

            return !res.IsNull && (int)res == 1;
        }
        catch
        {
            return false;
        }
    }

    public async Task RemoveDeviceStateAsync(Guid tenantId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        try
        {
            string latestKey = $"gps:tenant:{tenantId}:unit:{deviceId}:latest";
            string stateVerKey = $"statever:tenant:{tenantId}:unit:{deviceId}";
            string shadowKey = BuildShadowKey(tenantId, deviceId);
            string setKey = $"gps:tenant:{tenantId}:units";
            await _db.KeyDeleteAsync(new RedisKey[] { latestKey, stateVerKey, shadowKey });
            await _db.SetRemoveAsync(setKey, deviceId.ToString());
        }
        catch
        {
            // Best-effort cache cleanup
        }
    }

    public async Task<IReadOnlyDictionary<string, double>> UpdateDeviceMetricsShadowAsync(
        Guid tenantId,
        Guid deviceId,
        IReadOnlyDictionary<string, double> numericMetrics,
        DateTime recordedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var deltas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (numericMetrics is null || numericMetrics.Count == 0)
        {
            return deltas;
        }

        string shadowKey = BuildShadowKey(tenantId, deviceId);
        try
        {
            var existingEntries = await _db.HashGetAllAsync(shadowKey);
            var existingMap = new Dictionary<string, double>(existingEntries.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in existingEntries)
            {
                string field = entry.Name.ToString();
                if (!field.StartsWith("__", StringComparison.Ordinal) &&
                    double.TryParse(entry.Value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                {
                    existingMap[field] = parsed;
                }
            }

            var updates = new List<HashEntry>(numericMetrics.Count + 1);
            foreach (var (metricKey, value) in numericMetrics)
            {
                if (string.IsNullOrWhiteSpace(metricKey) || !double.IsFinite(value))
                {
                    continue;
                }

                if (!existingMap.TryGetValue(metricKey, out double prevVal) || Math.Abs(prevVal - value) > 0.0005d)
                {
                    deltas[metricKey] = value;
                }

                updates.Add(new HashEntry(metricKey, value.ToString("G17", System.Globalization.CultureInfo.InvariantCulture)));
            }

            if (updates.Count > 0)
            {
                updates.Add(new HashEntry("__updated_ticks", recordedAtUtc.ToUniversalTime().Ticks));
                await _db.HashSetAsync(shadowKey, updates.ToArray());
                await _db.KeyExpireAsync(shadowKey, TimeSpan.FromDays(30));
            }
        }
        catch
        {
            // Best-effort Redis shadow update; PostgreSQL remains durable source of truth.
        }

        return deltas;
    }

    public async Task<IReadOnlyDictionary<string, double>?> GetDeviceMetricsShadowAsync(
        Guid tenantId,
        Guid deviceId,
        CancellationToken cancellationToken = default)
    {
        string shadowKey = BuildShadowKey(tenantId, deviceId);
        try
        {
            var entries = await _db.HashGetAllAsync(shadowKey);
            if (entries is null || entries.Length == 0)
            {
                return null;
            }

            var map = new Dictionary<string, double>(entries.Length, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                string field = entry.Name.ToString();
                if (!field.StartsWith("__", StringComparison.Ordinal) &&
                    double.TryParse(entry.Value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val))
                {
                    map[field] = val;
                }
            }

            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildShadowKey(Guid tenantId, Guid deviceId) => $"iot:shadow:{tenantId}:{deviceId}";
}
