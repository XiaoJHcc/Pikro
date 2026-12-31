namespace PhotoViewer.Core.Remote;

/// <summary>
/// 相机安全凭据存储：按稳定档案 ID 存取或删除 SSH 凭据与权威主机密钥 SHA-256 指纹。
/// <para>主机密钥指纹唯一真源在本存储，历史档案不重复保存第二份指纹。</para>
/// </summary>
public interface ICameraCredentialStore
{
    /// <summary>读取指定档案的 SSH 凭据；未保存时返回 null。</summary>
    Task<CameraSshCredentials?> GetSshCredentialsAsync(
        string profileId,
        CancellationToken cancellationToken = default);

    /// <summary>保存指定档案的 SSH 凭据。</summary>
    Task SaveSshCredentialsAsync(
        string profileId,
        CameraSshCredentials credentials,
        CancellationToken cancellationToken = default);

    /// <summary>删除指定档案的 SSH 凭据。</summary>
    Task DeleteSshCredentialsAsync(
        string profileId,
        CancellationToken cancellationToken = default);

    /// <summary>读取指定档案已信任的主机密钥 SHA-256 指纹；首次连接尚未信任时返回 null。</summary>
    Task<string?> GetHostKeySha256Async(
        string profileId,
        CancellationToken cancellationToken = default);

    /// <summary>保存指定档案的权威主机密钥 SHA-256 指纹。</summary>
    Task SaveHostKeySha256Async(
        string profileId,
        string sha256Fingerprint,
        CancellationToken cancellationToken = default);

    /// <summary>删除指定档案的主机密钥 SHA-256 指纹。</summary>
    Task DeleteHostKeySha256Async(
        string profileId,
        CancellationToken cancellationToken = default);
}
