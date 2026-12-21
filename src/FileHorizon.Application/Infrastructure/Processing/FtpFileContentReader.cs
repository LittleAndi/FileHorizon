using FileHorizon.Application.Abstractions;
using FileHorizon.Application.Common;
using FileHorizon.Application.Configuration;
using FileHorizon.Application.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FileHorizon.Application.Infrastructure.Processing;

/// <summary>
/// Reads files from FTP/FTPS sources. The source is found by host, port and path prefix (the orchestrator only
/// has the identity key), and its credentials are resolved through <see cref="ISecretResolver"/>. When no
/// configured source matches, it connects anonymously, like the SFTP reader.
/// </summary>
public sealed class FtpFileContentReader(
    ILogger<FtpFileContentReader> logger,
    IFtpClientFactory clientFactory,
    IOptionsMonitor<RemoteFileSourcesOptions> remoteOptions,
    ISecretResolver secretResolver) : IFileContentReader
{
    private readonly ILogger<FtpFileContentReader> _logger = logger;
    private readonly IFtpClientFactory _factory = clientFactory;
    private readonly IOptionsMonitor<RemoteFileSourcesOptions> _remoteOptions = remoteOptions;
    private readonly ISecretResolver _secretResolver = secretResolver;

    public async Task<Result<FileAttributesInfo>> GetAttributesAsync(FileReference file, CancellationToken ct)
    {
        if (!TryValidate(file, out var host, out var port, out var remotePath, out var invalid))
        {
            return Result<FileAttributesInfo>.Failure(invalid);
        }
        IFtpFileClient? client = null;
        try
        {
            client = await CreateClientAsync(file, host, port, remotePath, ct).ConfigureAwait(false);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            var info = await client.GetFileInfoAsync(remotePath, ct).ConfigureAwait(false);
            if (info is null)
            {
                return Result<FileAttributesInfo>.Failure(Error.Unspecified("Ftp.NotFound", $"FTP file not found: {remotePath}"));
            }
            return Result<FileAttributesInfo>.Success(new FileAttributesInfo(info.Size, info.LastWriteTimeUtc, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read attributes over FTP: {Host}:{Port}{Path}", host, port, remotePath);
            return Result<FileAttributesInfo>.Failure(Error.Unspecified("Ftp.ReadAttributesFailed", ex.Message));
        }
        finally
        {
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<Result<Stream>> OpenReadAsync(FileReference file, CancellationToken ct)
    {
        if (!TryValidate(file, out var host, out var port, out var remotePath, out var invalid))
        {
            return Result<Stream>.Failure(invalid);
        }
        // No await using: the connection must stay open for the stream's lifetime.
        IFtpFileClient? client = null;
        try
        {
            client = await CreateClientAsync(file, host, port, remotePath, ct).ConfigureAwait(false);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            var stream = await client.OpenReadAsync(remotePath, ct).ConfigureAwait(false);
            // The connection is closed when the caller disposes the returned stream.
            return Result<Stream>.Success(new ClientBoundStream(stream, client));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            _logger.LogWarning(ex, "Failed to open FTP stream: {Host}:{Port}{Path}", host, port, remotePath);
            return Result<Stream>.Failure(Error.Unspecified("Ftp.OpenReadFailed", ex.Message));
        }
        catch
        {
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IFtpFileClient> CreateClientAsync(FileReference file, string host, int port, string remotePath, CancellationToken ct)
    {
        var source = FindSource(file.SourceName, host, port, remotePath);
        if (source is null)
        {
            _logger.LogDebug("No FTP source matched for {Host}:{Port}{Path}; using anonymous", host, port, remotePath);
            return _factory.Create(host, port, null, null, passive: true, allowInvalidCertificate: false);
        }
        var password = await _secretResolver.ResolveSecretAsync(source.PasswordSecretRef, ct).ConfigureAwait(false);
        return _factory.Create(source.Host, source.Port, source.Username, password, source.Passive, source.AllowInvalidCertificate);
    }

    private FtpSourceOptions? FindSource(string? sourceName, string host, int port, string remotePath)
    {
        var sources = _remoteOptions.CurrentValue.Ftp;
        if (!string.IsNullOrWhiteSpace(sourceName))
        {
            var named = sources.FirstOrDefault(s => string.Equals(s.Name, sourceName, StringComparison.OrdinalIgnoreCase));
            if (named is not null) return named;
            _logger.LogDebug("No FTP source named {SourceName}; matching by host, port and path instead", sourceName);
        }
        // Several sources can share a host; the one with the longest matching RemotePath is the most specific.
        return sources
            .Where(s => string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase) && s.Port == port)
            .Where(s => IsUnder(remotePath, s.RemotePath))
            .OrderByDescending(s => s.RemotePath.Length)
            .FirstOrDefault();
    }

    /// <summary>True when the path is the directory itself or inside it; "/in" does not cover "/inbox/a.txt".</summary>
    private static bool IsUnder(string path, string? directory)
    {
        var dir = (directory ?? "/").TrimEnd('/');
        return dir.Length == 0
            || path.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, dir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryValidate(FileReference file, out string host, out int port, out string path, out Error error)
    {
        host = string.Empty; port = 21; path = string.Empty; error = default;
        if (!string.Equals(file.Scheme, "ftp", StringComparison.OrdinalIgnoreCase))
        {
            error = Error.Validation.Invalid($"FtpFileContentReader received non-ftp scheme '{file.Scheme}'");
            return false;
        }
        if (!string.IsNullOrWhiteSpace(file.Host) && file.Port is not null)
        {
            host = file.Host!; port = file.Port.Value; path = file.Path;
            return true;
        }
        // Identity key form: ftp://host:port/absolute/path. The path is used verbatim so names with
        // spaces, '#', '?', '%' or non-ASCII reach the server exactly as listed.
        if (ProtocolIdentity.TryParseRemoteKey(file.Path, out var scheme, out var keyHost, out var keyPort, out var keyPath)
            && string.Equals(scheme, "ftp", StringComparison.OrdinalIgnoreCase))
        {
            host = keyHost; port = keyPort > 0 ? keyPort : 21; path = keyPath;
            return true;
        }
        error = Error.Validation.Invalid("Invalid FTP file reference; host/port/path missing");
        return false;
    }
}
