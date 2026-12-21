namespace FileHorizon.Application.Abstractions;

/// <summary>
/// An FTP connection that can also download. Kept separate from <see cref="IRemoteFileClient"/> so the SFTP client
/// and the poller fakes don't need a read path they never use.
/// </summary>
public interface IFtpFileClient : IRemoteFileClient
{
    /// <summary>
    /// Opens a forward-only read stream on the exact remote path. The connection stays open until the owner
    /// disposes this client, so the caller must dispose the client after it has finished with the stream.
    /// </summary>
    Task<Stream> OpenReadAsync(string fullPath, CancellationToken ct);
}

public interface IFtpClientFactory
{
    IFtpFileClient Create(string host, int port, string? username, string? password, bool passive, bool allowInvalidCertificate);
}
