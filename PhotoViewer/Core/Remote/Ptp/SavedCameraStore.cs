using System.Text.Json;
using System.Text.Json.Serialization;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.Remote.Ptp;

/// <summary>
/// 历史相机档案与稳定 16 字节 InitiatorGuid 的本地存储（<c>saved-cameras.json</c>）。
/// 只保存用户可见档案与连接地址；SSH 凭据与主机密钥指纹由 <see cref="ICameraCredentialStore"/> 独占保存。
/// </summary>
public sealed class SavedCameraStore
{
    private const string FileName = "saved-cameras.json";
    private const int CurrentVersion = 1;

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>按应用数据根创建存储，文件落在 <see cref="AppDataRoot.Root"/> 下。</summary>
    public SavedCameraStore()
        : this(AppDataRoot.Root)
    {
    }

    /// <summary>按显式数据根目录创建存储，供隔离运行与自检使用。</summary>
    /// <param name="rootDirectory">数据根目录。</param>
    public SavedCameraStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _filePath = Path.Combine(Path.GetFullPath(rootDirectory), FileName);
    }

    /// <summary>历史档案文件路径。</summary>
    public string FilePath => _filePath;

    /// <summary>读取全部历史相机档案；文件缺失或损坏时返回空列表。</summary>
    public async Task<IReadOnlyList<SavedCameraProfile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedCameraDocument document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
            return document.Cameras
                .Select(ToProfile)
                .Where(profile => profile is not null)
                .Select(profile => profile!)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>整体覆盖保存历史相机档案列表。</summary>
    public async Task SaveAsync(
        IReadOnlyList<SavedCameraProfile> profiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedCameraDocument document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
            document.Cameras = profiles.Select(ToEntry).ToList();
            await WriteDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>按稳定档案 ID 新增或更新一条历史相机档案。</summary>
    public async Task UpsertAsync(SavedCameraProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedCameraDocument document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
            SavedCameraEntry entry = ToEntry(profile);
            int index = document.Cameras.FindIndex(item =>
                string.Equals(item.ProfileId, profile.ProfileId, StringComparison.Ordinal));
            if (index >= 0)
                document.Cameras[index] = entry;
            else
                document.Cameras.Add(entry);
            await WriteDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>按稳定档案 ID 删除历史相机档案。</summary>
    public async Task DeleteAsync(string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedCameraDocument document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
            if (document.Cameras.RemoveAll(item =>
                    string.Equals(item.ProfileId, profileId, StringComparison.Ordinal)) > 0)
            {
                await WriteDocumentAsync(document, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>读取或生成稳定 16 字节 InitiatorGuid；首次生成后立即落盘。</summary>
    public async Task<Guid> GetOrCreateInitiatorGuidAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SavedCameraDocument document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
            if (Guid.TryParse(document.InitiatorGuid, out Guid parsed) && parsed != Guid.Empty)
                return parsed;

            Guid created = Guid.NewGuid();
            document.InitiatorGuid = created.ToString("N");
            await WriteDocumentAsync(document, cancellationToken).ConfigureAwait(false);
            return created;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SavedCameraDocument> LoadDocumentAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return new SavedCameraDocument();

        try
        {
            await using FileStream stream = new(
                _filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            SavedCameraDocument? document = await JsonSerializer
                .DeserializeAsync(stream, SavedCameraJsonContext.Default.SavedCameraDocument, cancellationToken)
                .ConfigureAwait(false);
            return document ?? new SavedCameraDocument();
        }
        catch (JsonException)
        {
            return new SavedCameraDocument();
        }
        catch (IOException)
        {
            return new SavedCameraDocument();
        }
    }

    private async Task WriteDocumentAsync(SavedCameraDocument document, CancellationToken cancellationToken)
    {
        document.Version = CurrentVersion;
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temporaryPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream stream = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer
                    .SerializeAsync(stream, document, SavedCameraJsonContext.Default.SavedCameraDocument, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, _filePath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    private static SavedCameraEntry ToEntry(SavedCameraProfile profile)
        => new()
        {
            ProfileId = profile.ProfileId,
            Brand = profile.Brand,
            DisplayName = profile.DisplayName,
            ModelName = profile.ModelName,
            SerialNumber = profile.SerialNumber,
            LastHost = profile.LastHost,
            RequiresSsh = profile.RequiresSsh,
            LastSlotId = profile.LastSlotId,
            LastConnectedUtc = profile.LastConnectedUtc,
        };

    private static SavedCameraProfile? ToProfile(SavedCameraEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProfileId))
            return null;

        return new SavedCameraProfile(
            entry.ProfileId,
            Enum.IsDefined(entry.Brand) ? entry.Brand : CameraBrand.Sony,
            entry.DisplayName ?? string.Empty,
            entry.ModelName ?? string.Empty,
            entry.SerialNumber ?? string.Empty,
            entry.LastHost ?? string.Empty,
            entry.RequiresSsh,
            entry.LastSlotId,
            entry.LastConnectedUtc);
    }
}

internal sealed class SavedCameraDocument
{
    public int Version { get; set; } = 1;

    public string? InitiatorGuid { get; set; }

    public List<SavedCameraEntry> Cameras { get; set; } = [];
}

internal sealed class SavedCameraEntry
{
    public string? ProfileId { get; set; }

    public CameraBrand Brand { get; set; } = CameraBrand.Sony;

    public string? DisplayName { get; set; }

    public string? ModelName { get; set; }

    public string? SerialNumber { get; set; }

    public string? LastHost { get; set; }

    public bool RequiresSsh { get; set; }

    public uint? LastSlotId { get; set; }

    public DateTimeOffset? LastConnectedUtc { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SavedCameraDocument))]
internal sealed partial class SavedCameraJsonContext : JsonSerializerContext
{
}
