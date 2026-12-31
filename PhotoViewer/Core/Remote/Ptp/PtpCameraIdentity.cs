using System.Globalization;
using System.Security.Cryptography;
using PhotoViewer.Core.Storage;
using PtpRemote.Sdi.Contents;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>
/// Sony PTP 内容条目的三类身份计算：存储身份、逻辑分组键与预取元数据。
/// 全零序列号与全零 UMID 都是相机占位值，回退到档案 ID 或会话代际，绝不跨设备/跨连接碰撞。
/// </summary>
internal static class PtpCameraIdentity
{
    public const string StorageProvider = "sony-ptp";
    public const string FolderStorageProvider = "sony-ptp-folder";

    public static bool HasNonZeroText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (char character in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character) && character != '0') return true;
        }

        return false;
    }

    public static bool HasNonZeroBytes(ReadOnlySpan<byte> value)
    {
        foreach (byte item in value)
        {
            if (item != 0) return true;
        }

        return false;
    }

    public static string DeviceKey(string? serialNumber, string profileId)
        => HasNonZeroText(serialNumber) ? serialNumber!.Trim() : profileId;

    public static string MediaKey(ContentDatabaseInfo databaseInfo, long sessionGeneration)
    {
        ArgumentNullException.ThrowIfNull(databaseInfo);
        if (!HasNonZeroBytes(databaseInfo.PhysicalMediaId)
            && !HasNonZeroBytes(databaseInfo.DatabaseId))
        {
            return string.Create(CultureInfo.InvariantCulture, $"s{sessionGeneration}");
        }

        byte[] payload = new byte[databaseInfo.PhysicalMediaId.Length + databaseInfo.DatabaseId.Length];
        databaseInfo.PhysicalMediaId.CopyTo(payload, 0);
        databaseInfo.DatabaseId.CopyTo(payload, databaseInfo.PhysicalMediaId.Length);
        byte[] hash = SHA256.HashData(payload);
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    public static bool HasStableUmid(ContentFileInfo file)
        => file.Umid.Length == 32 && HasNonZeroBytes(file.Umid);

    public static string EntryKey(
        ContentInfo content,
        ContentFileInfo file,
        long sessionGeneration)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(file);
        if (HasStableUmid(file)) return Convert.ToHexString(file.Umid).ToLowerInvariant();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"s{sessionGeneration}:d{content.DirNumber}:c{content.ContentId}");
    }

    public static string LogicalGroupKey(
        ContentDatabaseInfo databaseInfo,
        ContentInfo content,
        long sessionGeneration)
    {
        ArgumentNullException.ThrowIfNull(databaseInfo);
        ArgumentNullException.ThrowIfNull(content);
        string mediaKey = MediaKey(databaseInfo, sessionGeneration);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{mediaKey}/{databaseInfo.SlotId}/{content.DirNumber}/{content.ContentId}");
    }

    public static StorageItemId FileStorageId(
        string deviceKey,
        string mediaKey,
        uint slotId,
        string entryKey,
        ushort fileId)
        => StorageItemId.FromProvider(
            StorageProvider,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{deviceKey}/{mediaKey}/{slotId}/{entryKey}/{fileId}"));

    public static string? UmidHex(ContentFileInfo file)
        => HasStableUmid(file) ? Convert.ToHexString(file.Umid).ToLowerInvariant() : null;

    public static string FolderStorageKey(
        string deviceKey,
        string mediaKey,
        uint slotId,
        CameraDateBucket? dateBucket)
    {
        string dateScope = dateBucket is { } bucket
            ? bucket.LocalTimeMs.ToString(CultureInfo.InvariantCulture)
            : "all";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{deviceKey}/{mediaKey}/{slotId}/{dateScope}");
    }

    public static DateTime? LocalMillisToWallClock(ulong milliseconds)
    {
        if (milliseconds == 0) return null;
        return DateTime.SpecifyKind(
            DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds).UtcDateTime,
            DateTimeKind.Unspecified);
    }

    public static DateTimeOffset? LocalMillisToDateTimeOffset(ulong milliseconds)
    {
        if (milliseconds == 0) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
    }

    public static TimeSpan? ComputeCaptureTzOffset(ulong utcMilliseconds, ulong localMilliseconds)
    {
        if (utcMilliseconds == 0 || localMilliseconds == 0) return null;
        long difference = unchecked((long)localMilliseconds - (long)utcMilliseconds);
        TimeSpan offset = TimeSpan.FromMilliseconds(difference);
        return offset >= TimeSpan.FromHours(-14) && offset <= TimeSpan.FromHours(14) ? offset : null;
    }

    public static long NextDayBoundaryUtcMilliseconds(long localTimeMs)
    {
        DateTime wallClock = DateTimeOffset.FromUnixTimeMilliseconds(localTimeMs).UtcDateTime;
        DateTime nextMidnight = wallClock.Date.AddDays(1);
        return new DateTimeOffset(DateTime.SpecifyKind(nextMidnight, DateTimeKind.Utc))
            .ToUnixTimeMilliseconds();
    }

    public static string BuildRevisionVersion(ContentDatabaseInfo databaseInfo)
        => string.Create(CultureInfo.InvariantCulture, $"dt:{databaseInfo.DataTime}");
}
