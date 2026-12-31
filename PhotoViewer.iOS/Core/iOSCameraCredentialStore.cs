using System.Text;
using Foundation;
using PhotoViewer.Core.Remote;
using Security;

namespace PhotoViewer.iOS.Core;

/// <summary>
/// iOS Keychain 相机凭据存储：按稳定相机档案 ID 存取 SSH 凭据与权威主机密钥 SHA-256 指纹。
/// 所有条目使用 <see cref="SecAccessible.AfterFirstUnlockThisDeviceOnly"/>，
/// Service 前缀绑定当前应用 Bundle Identifier 以隔离标准版与 AI 版。
/// </summary>
internal sealed class iOSCameraCredentialStore : ICameraCredentialStore
{
    private const string SshAccountPrefix = "ssh:";
    private const string HostKeyAccountPrefix = "hostkey:";

    private readonly string _sshService;
    private readonly string _hostKeyService;

    /// <summary>创建绑定当前应用身份与版别的 Keychain 存储。</summary>
    internal iOSCameraCredentialStore()
    {
        string bundleId = NSBundle.MainBundle.BundleIdentifier ?? "cc.xiaojh.pikro";
        _sshService = bundleId + ".camera.ssh";
        _hostKeyService = bundleId + ".camera.hostkey";
    }

    /// <summary>Keychain 服务名（供验收核对版别隔离）。</summary>
    internal string SshService => _sshService;

    /// <summary>Keychain 主机指纹服务名（供验收核对版别隔离）。</summary>
    internal string HostKeyService => _hostKeyService;

    public Task<CameraSshCredentials?> GetSshCredentialsAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? payload = ReadRecord(_sshService, SshAccountPrefix + profileId, cancellationToken);
        return Task.FromResult(payload is null ? null : DecodeCredentials(payload));
    }

    public Task SaveSshCredentialsAsync(
        string profileId,
        CameraSshCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        ArgumentNullException.ThrowIfNull(credentials);
        cancellationToken.ThrowIfCancellationRequested();
        WriteRecord(_sshService, SshAccountPrefix + profileId, EncodeCredentials(credentials), cancellationToken);
        return Task.CompletedTask;
    }

    public Task DeleteSshCredentialsAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        DeleteRecord(_sshService, SshAccountPrefix + profileId, cancellationToken);
        return Task.CompletedTask;
    }

    public Task<string?> GetHostKeySha256Async(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? payload = ReadRecord(_hostKeyService, HostKeyAccountPrefix + profileId, cancellationToken);
        if (payload is null || payload.Length == 0) return Task.FromResult<string?>(null);
        string fingerprint = Encoding.UTF8.GetString(payload).Trim();
        return Task.FromResult<string?>(fingerprint.Length == 0 ? null : fingerprint);
    }

    public Task SaveHostKeySha256Async(
        string profileId,
        string sha256Fingerprint,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Fingerprint);
        cancellationToken.ThrowIfCancellationRequested();
        WriteRecord(
            _hostKeyService,
            HostKeyAccountPrefix + profileId,
            Encoding.UTF8.GetBytes(sha256Fingerprint.Trim()),
            cancellationToken);
        return Task.CompletedTask;
    }

    public Task DeleteHostKeySha256Async(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        ValidateProfileId(profileId);
        cancellationToken.ThrowIfCancellationRequested();
        DeleteRecord(_hostKeyService, HostKeyAccountPrefix + profileId, cancellationToken);
        return Task.CompletedTask;
    }

    private static void ValidateProfileId(string profileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
    }

    private static byte[]? ReadRecord(string service, string account, CancellationToken cancellationToken)
    {
        using var query = new SecRecord(SecKind.GenericPassword)
        {
            Service = service,
            Account = account,
            Synchronizable = false,
        };
        using NSData? data = SecKeyChain.QueryAsData(query, false, out SecStatusCode status);
        cancellationToken.ThrowIfCancellationRequested();
        if (status == SecStatusCode.ItemNotFound) return null;
        if (status != SecStatusCode.Success)
            throw new IOException($"读取相机 Keychain 条目失败：{status}");
        return data?.ToArray();
    }

    private static void WriteRecord(
        string service,
        string account,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        using NSData data = NSData.FromArray(payload);
        using var query = new SecRecord(SecKind.GenericPassword)
        {
            Service = service,
            Account = account,
            Synchronizable = false,
        };
        using var record = new SecRecord(SecKind.GenericPassword)
        {
            Service = service,
            Account = account,
            Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
            ValueData = data,
            Synchronizable = false,
        };
        SecStatusCode status = SecKeyChain.Add(record);
        if (status == SecStatusCode.DuplicateItem)
        {
            using var update = new SecRecord(SecKind.GenericPassword)
            {
                ValueData = data,
            };
            status = SecKeyChain.Update(query, update);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (status != SecStatusCode.Success)
            throw new IOException($"写入相机 Keychain 条目失败：{status}");
    }

    private static void DeleteRecord(string service, string account, CancellationToken cancellationToken)
    {
        using var query = new SecRecord(SecKind.GenericPassword)
        {
            Service = service,
            Account = account,
            Synchronizable = false,
        };
        SecStatusCode status = SecKeyChain.Remove(query);
        cancellationToken.ThrowIfCancellationRequested();
        if (status is SecStatusCode.Success or SecStatusCode.ItemNotFound) return;
        throw new IOException($"删除相机 Keychain 条目失败：{status}");
    }

    private static byte[] EncodeCredentials(CameraSshCredentials credentials)
    {
        byte[] username = Encoding.UTF8.GetBytes(credentials.Username ?? string.Empty);
        byte[] password = Encoding.UTF8.GetBytes(credentials.Password ?? string.Empty);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(username.Length);
            writer.Write(username);
            writer.Write(password.Length);
            writer.Write(password);
        }

        return stream.ToArray();
    }

    private static CameraSshCredentials? DecodeCredentials(byte[] payload)
    {
        try
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
            string? username = ReadString(reader, stream);
            if (username is null) return null;
            string? password = ReadString(reader, stream);
            if (password is null) return null;
            return new CameraSshCredentials(username, password);
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or FormatException)
        {
            return null;
        }
    }

    private static string? ReadString(BinaryReader reader, MemoryStream stream)
    {
        if (stream.Length - stream.Position < sizeof(int)) return null;
        int length = reader.ReadInt32();
        if (length < 0 || length > stream.Length - stream.Position) return null;
        return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }
}
