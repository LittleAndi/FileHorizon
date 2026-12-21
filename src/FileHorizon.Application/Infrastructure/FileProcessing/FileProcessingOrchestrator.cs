using FileHorizon.Application.Abstractions;
using FileHorizon.Application.Common;
using FileHorizon.Application.Common.Telemetry;
using FileHorizon.Application.Configuration;
using FileHorizon.Application.Infrastructure.Remote;
using FileHorizon.Application.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace FileHorizon.Application.Infrastructure.FileProcessing;

/// <summary>
/// Orchestrated processor: routes incoming file events to one or more destinations, reads content via protocol-specific reader,
/// and writes via destination sink. Initial implementation handles a single local destination.
/// </summary>
public sealed class FileProcessingOrchestrator(
    IFileRouter router,
    IEnumerable<IFileContentReader> readers,
    IEnumerable<IFileSink> sinks,
    IOptionsMonitor<DestinationsOptions> destinations,
    IOptionsMonitor<IdempotencyOptions> idempotencyOptions,
    IOptionsMonitor<RemoteFileSourcesOptions> remoteSources,
    IIdempotencyStore idempotencyStore,
    ISftpClientFactory sftpFactory,
    ISecretResolver secretResolver,
    ILogger<SftpRemoteFileClient> sftpClientLogger,
    ILogger<FtpRemoteFileClient> ftpClientLogger,
    IFileContentPublisher publisher,
    IFileTypeDetector fileTypeDetector,
    ILogger<FileProcessingOrchestrator> logger,
    IFtpClientFactory? ftpClientFactory = null) : IFileProcessor
{
    private readonly IFileRouter _router = router;
    private readonly IEnumerable<IFileContentReader> _readers = readers;
    private readonly IEnumerable<IFileSink> _sinks = sinks;
    private readonly IOptionsMonitor<DestinationsOptions> _destinations = destinations;
    private readonly IOptionsMonitor<IdempotencyOptions> _idempotencyOptions = idempotencyOptions;
    private readonly IIdempotencyStore _idempotencyStore = idempotencyStore;
    private readonly IOptionsMonitor<RemoteFileSourcesOptions> _remoteSources = remoteSources;
    private readonly ISftpClientFactory _sftpFactory = sftpFactory;
    private readonly ISecretResolver _secretResolver = secretResolver;
    private readonly ILogger<SftpRemoteFileClient> sftpClientLogger = sftpClientLogger;
    private readonly ILogger<FtpRemoteFileClient> ftpClientLogger = ftpClientLogger;
    private readonly ILogger<FileProcessingOrchestrator> _logger = logger;
    private readonly IFileContentPublisher _publisher = publisher;
    private readonly IFileTypeDetector _fileTypeDetector = fileTypeDetector;
    private readonly IFtpClientFactory? _ftpClientFactory = ftpClientFactory;

    public async Task<Result> ProcessAsync(FileEvent fileEvent, CancellationToken ct)
    {
        using var activity = TelemetryInstrumentation.ActivitySource.StartActivity("file.orchestrate", ActivityKind.Internal);
        activity?.SetTag("file.protocol", fileEvent.Protocol);
        activity?.SetTag("file.source_path", fileEvent.Metadata.SourcePath);

        // Idempotency check (optional): skip files whose exact version was already transferred.
        var idemp = _idempotencyOptions.CurrentValue;
        string? idempotencyKey = null;
        if (idemp.Enabled)
        {
            idempotencyKey = FileIdentity.BuildIdempotencyKey(fileEvent.Metadata);
            if (await IsAlreadyProcessedAsync(idempotencyKey, ct).ConfigureAwait(false))
            {
                _logger.LogDebug("Skipping already-transferred file {Key}", idempotencyKey);
                activity?.SetTag("file.skipped", "idempotent");
                TelemetryInstrumentation.FilesSkippedIdempotent.Add(1, KeyValuePair.Create<string, object?>("file.protocol", fileEvent.Protocol));
                return Result.Skipped();
            }
        }

        // Route to destinations (currently handle single destination only)
        var planResult = await GetFirstDestinationPlanAsync(fileEvent, ct).ConfigureAwait(false);
        if (planResult.IsFailure)
        {
            return Result.Failure(planResult.Error);
        }
        if (planResult.Value is null)
        {
            activity?.SetTag("file.skipped", "no_route");
            return Result.Skipped(); // nothing to do; intentionally not marked so a routing fix transfers it
        }
        var plan = planResult.Value;

        // Open source stream via helper
        var open = await OpenSourceStreamAsync(fileEvent, ct).ConfigureAwait(false);
        if (open.IsFailure)
        {
            return Result.Failure(open.Error);
        }
        await using var stream = open.Value!;

        var dispatchResult = await DispatchDestinationAsync(fileEvent, plan, stream, ct).ConfigureAwait(false);

        // Mark only after a successful transfer so a crash or failure mid-transfer is retried,
        // never permanently suppressed (bias: rare duplicate over silent loss).
        if (dispatchResult.IsSuccess && idempotencyKey is not null)
        {
            await MarkProcessedBestEffortAsync(idempotencyKey, idemp, ct).ConfigureAwait(false);
        }
        return dispatchResult;
    }

    private async Task<Result> ProcessServiceBusAsync(FileEvent fileEvent, DestinationPlan plan, Stream stream, CancellationToken ct)
    {
        using var publishActivity = TelemetryInstrumentation.ActivitySource.StartActivity("servicebus.publish", ActivityKind.Producer);
        publishActivity?.SetTag("messaging.system", "azure.servicebus");
        publishActivity?.SetTag("messaging.destination", plan.DestinationName);
        // Read entire content as raw bytes (binary-safe). We also take a prefix sample for content sniffing.
        byte[] contentBytes;
        byte[] sampleBuffer;
        const int sampleSize = 4096; // align with ContentDetectionOptions default
        using (var ms = new MemoryStream())
        {
            if (stream.CanSeek)
            {
                var originalPos = stream.Position;
                var toRead = (int)Math.Min(sampleSize, stream.Length - stream.Position);
                sampleBuffer = new byte[toRead];
                var read = await stream.ReadAsync(sampleBuffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read < toRead)
                {
                    Array.Resize(ref sampleBuffer, read);
                }
                stream.Position = originalPos; // rewind
            }
            else
            {
                sampleBuffer = Array.Empty<byte>();
            }
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
            contentBytes = ms.ToArray();
            if (sampleBuffer.Length == 0)
            {
                var altLen = Math.Min(sampleSize, contentBytes.Length);
                sampleBuffer = contentBytes.AsSpan(0, altLen).ToArray();
            }
        }

        var destinationConfig = _destinations.CurrentValue.ServiceBus
            .FirstOrDefault(x => string.Equals(x.Name, plan.DestinationName, StringComparison.OrdinalIgnoreCase));
        
        string? configuredContentType = destinationConfig?.ContentType;
        var detectedContentType = _fileTypeDetector.Detect(fileEvent.Metadata.SourcePath, sampleBuffer);
        var finalContentType = configuredContentType ?? detectedContentType ?? "application/octet-stream";
        publishActivity?.SetTag("messaging.content_type", finalContentType);
        
        var applicationProperties = BuildApplicationProperties(destinationConfig, fileEvent);
        var request = new FilePublishRequest(
            SourcePath: fileEvent.Metadata.SourcePath,
            FileName: Path.GetFileName(fileEvent.Metadata.SourcePath),
            Content: contentBytes,
            ContentType: finalContentType,
            DestinationName: plan.DestinationName,
            IsTopic: plan.IsTopic,
            ApplicationProperties: applicationProperties
        );
        var publish = await _publisher.PublishAsync(request, ct).ConfigureAwait(false);
        if (publish.IsFailure)
        {
            publishActivity?.SetStatus(ActivityStatusCode.Error, publish.Error.ToString());
            return publish; // propagate failure
        }
        publishActivity?.SetStatus(ActivityStatusCode.Ok);

        await stream.DisposeAsync().ConfigureAwait(false);
        await DeleteSourceIfRequestedAsync(fileEvent, ct).ConfigureAwait(false);
        return Result.Success();
    }

    private async Task<Result> ProcessLocalAsync(FileEvent fileEvent, DestinationPlan plan, Stream stream, CancellationToken ct)
    {
        var destRoot = ResolveLocalDestinationRoot(plan.DestinationName);
        if (destRoot is null)
        {
            _logger.LogWarning("Unknown local destination {Dest}", plan.DestinationName);
            return Result.Failure(Error.Validation.Invalid($"Unknown destination '{plan.DestinationName}'"));
        }
        var targetRef = new FileReference(
            Scheme: "local",
            Host: null,
            Port: null,
            Path: System.IO.Path.Combine(destRoot, plan.TargetPath),
            SourceName: plan.DestinationName);
        var sink = _sinks.FirstOrDefault(s => string.Equals(s.Name, "Local", StringComparison.OrdinalIgnoreCase));
        if (sink is null)
        {
            return Result.Failure(Error.Unspecified("Sink.LocalMissing", "Local sink not registered"));
        }
        var write = await sink.WriteAsync(targetRef, stream, plan.Options, ct).ConfigureAwait(false);
        if (write.IsFailure)
        {
            return Result.Failure(write.Error);
        }
        await stream.DisposeAsync().ConfigureAwait(false);
        await DeleteSourceIfRequestedAsync(fileEvent, ct).ConfigureAwait(false);
        return Result.Success();
    }

    private async Task<Result> ProcessAzureBlobAsync(FileEvent fileEvent, DestinationPlan plan, Stream stream, CancellationToken ct)
    {
        var destination = _destinations.CurrentValue.AzureBlob
            .FirstOrDefault(x => string.Equals(x.Name, plan.DestinationName, StringComparison.OrdinalIgnoreCase));
        if (destination is null)
        {
            _logger.LogWarning("Unknown Azure Blob destination {Dest}", plan.DestinationName);
            return Result.Failure(Error.Validation.Invalid($"Unknown destination '{plan.DestinationName}'"));
        }
        var targetRef = new FileReference(
            Scheme: Infrastructure.Processing.AzureBlobFileSink.Scheme,
            Host: null,
            Port: null,
            Path: plan.TargetPath,
            SourceName: plan.DestinationName);
        var sink = _sinks.FirstOrDefault(s => string.Equals(s.Name, Infrastructure.Processing.AzureBlobFileSink.SinkName, StringComparison.OrdinalIgnoreCase));
        if (sink is null)
        {
            return Result.Failure(Error.Unspecified("Sink.AzureBlobMissing", "Azure Blob sink not registered"));
        }

        // Resolve the claim-check target before the blob write. Resolving it afterwards leaves a window where a
        // config hot-reload can drop the Service Bus entry between the two reads, failing the publish
        // non-transiently with a blob already on disk. Failing here means nothing has been written yet.
        ServiceBusDestinationOptions? claimCheckTarget = null;
        if (destination.ClaimCheck is { } preCheck)
        {
            claimCheckTarget = _destinations.CurrentValue.ServiceBus
                .FirstOrDefault(x => string.Equals(x.Name, preCheck.ServiceBusDestination, StringComparison.OrdinalIgnoreCase));
            if (claimCheckTarget is null)
            {
                _logger.LogWarning("Claim-check on blob destination {Dest} references unknown Service Bus destination {Target}",
                    destination.Name, preCheck.ServiceBusDestination);
                return Result.Failure(Error.Validation.Invalid(
                    $"Claim-check on blob destination '{destination.Name}' references unknown Service Bus destination '{preCheck.ServiceBusDestination}'"));
            }
        }

        var write = await sink.WriteAsync(targetRef, stream, plan.Options, ct).ConfigureAwait(false);
        if (write.IsFailure)
        {
            return Result.Failure(write.Error);
        }

        // Claim-check runs only after the upload reported success, so a pointer never names bytes that are
        // not in the container yet.
        if (destination.ClaimCheck is { } claimCheck)
        {
            var publish = await PublishClaimCheckAsync(fileEvent, destination, claimCheck, claimCheckTarget!, write.Value!, ct).ConfigureAwait(false);
            if (publish.IsFailure)
            {
                // Fail the whole transfer. The blob is written but nothing downstream knows about it, and
                // the caller only marks idempotency on success, so the file is retried rather than lost.
                return publish;
            }
        }

        await stream.DisposeAsync().ConfigureAwait(false);
        await DeleteSourceIfRequestedAsync(fileEvent, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>
    /// Publishes a pointer to a freshly written blob instead of its content (claim-check pattern).
    /// The message carries the blob's own content type and the <c>claimCheck</c> application property;
    /// the body is the envelope, not the file.
    /// </summary>
    private async Task<Result> PublishClaimCheckAsync(
        FileEvent fileEvent,
        AzureBlobDestinationOptions blobDestination,
        BlobClaimCheckOptions claimCheck,
        ServiceBusDestinationOptions serviceBusDestination,
        FileWriteReceipt receipt,
        CancellationToken ct)
    {
        using var activity = TelemetryInstrumentation.ActivitySource.StartActivity("claimcheck.publish", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "azure.servicebus");
        activity?.SetTag("messaging.destination", claimCheck.ServiceBusDestination);
        activity?.SetTag("blob.destination", blobDestination.Name);

        if (receipt.Location is null)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Storage.NoLocation");
            return Result.Failure(Error.Messaging.PublishError(
                $"Blob destination '{blobDestination.Name}' is claim-checked but the sink reported no blob location"));
        }
        // AbsoluteUri, not ToString(): the latter is the unescaped display form, so a blob whose name has a
        // space or non-ASCII character would produce a string a strict URL parser rejects.
        activity?.SetTag("blob.uri", receipt.Location.AbsoluteUri);

        // The content type describes what a consumer gets back when it fetches the blob, not the JSON it is
        // reading right now -- that is what lets a consumer treat a resolved pointer and an inline message
        // identically. It comes from the sink so the blob and the envelope can never disagree.
        var envelope = new ClaimCheckEnvelope(receipt.Location.AbsoluteUri, receipt.ContentType, receipt.BytesWritten);
        activity?.SetTag("messaging.content_type", receipt.ContentType);

        var applicationProperties = BuildApplicationProperties(serviceBusDestination, fileEvent);
        applicationProperties[ClaimCheckEnvelope.ApplicationPropertyName] = "true";

        var request = new FilePublishRequest(
            SourcePath: fileEvent.Metadata.SourcePath,
            FileName: Path.GetFileName(fileEvent.Metadata.SourcePath),
            Content: envelope.ToUtf8Json(),
            ContentType: receipt.ContentType,
            DestinationName: serviceBusDestination.Name,
            IsTopic: serviceBusDestination.IsTopic,
            ApplicationProperties: applicationProperties);

        var publish = await _publisher.PublishAsync(request, ct).ConfigureAwait(false);
        if (publish.IsFailure)
        {
            activity?.SetStatus(ActivityStatusCode.Error, publish.Error.ToString());
            _logger.LogError("Wrote blob {BlobUri} but failed to publish its claim-check to {Destination}: {Error}. The file will be retried, leaving the blob orphaned",
                receipt.Location, serviceBusDestination.Name, publish.Error);
            return publish;
        }
        activity?.SetStatus(ActivityStatusCode.Ok);
        _logger.LogInformation("Published claim-check for blob {BlobUri} ({Bytes} bytes) to {Destination}",
            receipt.Location, receipt.BytesWritten, serviceBusDestination.Name);
        return Result.Success();
    }

    /// <summary>
    /// Destination-configured properties first, then the runtime ones, which win on a key collision.
    /// The validator rejects configuring a reserved key, so a collision means config changed under us.
    /// </summary>
    private static Dictionary<string, string> BuildApplicationProperties(ServiceBusDestinationOptions? destinationConfig, FileEvent fileEvent)
    {
        var applicationProperties = new Dictionary<string, string>();
        if (destinationConfig?.ApplicationProperties is not null)
        {
            foreach (var kvp in destinationConfig.ApplicationProperties)
            {
                applicationProperties[kvp.Key] = kvp.Value;
            }
        }
        applicationProperties["fh.fileId"] = fileEvent.Id;
        applicationProperties["fh.protocol"] = fileEvent.Protocol;
        return applicationProperties;
    }

    private Task<Result> DispatchDestinationAsync(FileEvent fileEvent, DestinationPlan plan, Stream stream, CancellationToken ct) =>
        plan.Kind switch
        {
            Models.DestinationKind.ServiceBus => ProcessServiceBusAsync(fileEvent, plan, stream, ct),
            Models.DestinationKind.Local => ProcessLocalAsync(fileEvent, plan, stream, ct),
            Models.DestinationKind.AzureBlob => ProcessAzureBlobAsync(fileEvent, plan, stream, ct),
            Models.DestinationKind.Sftp => Task.FromResult(Result.Failure(Error.Unspecified("Destination.SftpUnsupported", "Sftp destination handling not implemented"))),
            _ => Task.FromResult(Result.Failure(Error.Unspecified("Destination.UnknownKind", $"Unhandled destination kind {plan.Kind}")))
        };

    /// <summary>
    /// Selects appropriate reader for the event protocol and opens the source stream.
    /// </summary>
    private async Task<Result<Stream>> OpenSourceStreamAsync(FileEvent fileEvent, CancellationToken ct)
    {
        var reader = SelectReader(fileEvent.Protocol);
        if (reader is null)
        {
            return Result<Stream>.Failure(Error.Validation.Invalid($"No reader for protocol '{fileEvent.Protocol}'"));
        }

        var sourceRef = new FileReference(
            Scheme: fileEvent.Protocol,
            Host: null,
            Port: null,
            Path: fileEvent.Metadata.SourcePath,
            SourceName: null);

        using var readActivity = TelemetryInstrumentation.ActivitySource.StartActivity("reader.open", ActivityKind.Internal);
        readActivity?.SetTag("file.protocol", fileEvent.Protocol);
        readActivity?.SetTag("file.source_path", sourceRef.Path);
        var open = await reader.OpenReadAsync(sourceRef, ct).ConfigureAwait(false);
        return open;
    }

    /// <summary>
    /// Routes the file event and returns the first destination plan if any, or null when there are no plans.
    /// </summary>
    private async Task<Result<DestinationPlan?>> GetFirstDestinationPlanAsync(FileEvent fileEvent, CancellationToken ct)
    {
        var route = await _router.RouteAsync(fileEvent, ct).ConfigureAwait(false);
        if (route.IsFailure)
        {
            return Result<DestinationPlan?>.Failure(route.Error);
        }
        var plans = route.Value!;
        if (plans.Count == 0)
        {
            return Result<DestinationPlan?>.Success(null);
        }
        return Result<DestinationPlan?>.Success(plans[0]);
    }

    private async Task<bool> IsAlreadyProcessedAsync(string key, CancellationToken ct)
    {
        try
        {
            return await _idempotencyStore.IsProcessedAsync(key, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Fail open: a store outage must never permanently suppress a transfer.
            _logger.LogWarning(ex, "Idempotency check failed for {Key}; proceeding with transfer", key);
            return false;
        }
    }

    private async Task MarkProcessedBestEffortAsync(string key, IdempotencyOptions idemp, CancellationToken ct)
    {
        try
        {
            TimeSpan? ttl = idemp.TtlSeconds > 0 ? TimeSpan.FromSeconds(idemp.TtlSeconds) : null;
            await _idempotencyStore.TryMarkProcessedAsync(key, ttl, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The transfer already succeeded; a failed mark only risks a duplicate, not loss.
            _logger.LogWarning(ex, "Failed to mark {Key} as processed; the file may be transferred again", key);
        }
    }

    private IFileContentReader? SelectReader(string protocol)
    {
        if (string.Equals(protocol, "local", StringComparison.OrdinalIgnoreCase))
        {
            var local = _readers.FirstOrDefault(r => r is Infrastructure.Processing.LocalFileContentReader);
            if (local is not null) return local;
            // Fallback: allow tests with substituted reader to still work even if concrete type not present.
            return _readers.FirstOrDefault();
        }
        if (string.Equals(protocol, "sftp", StringComparison.OrdinalIgnoreCase))
        {
            return _readers.FirstOrDefault(r => r is Infrastructure.Processing.SftpFileContentReader);
        }
        if (string.Equals(protocol, "ftp", StringComparison.OrdinalIgnoreCase))
        {
            return _readers.FirstOrDefault(r => r is Infrastructure.Processing.FtpFileContentReader);
        }
        return null;
    }

    private string? ResolveLocalDestinationRoot(string destinationName)
    {
        var d = _destinations.CurrentValue.Local.FirstOrDefault(x => string.Equals(x.Name, destinationName, StringComparison.OrdinalIgnoreCase));
        return d?.RootPath;
    }

    private Task DeleteSourceIfRequestedAsync(FileEvent fileEvent, CancellationToken ct)
    {
        if (!fileEvent.DeleteAfterTransfer) return Task.CompletedTask; // no deletion requested
        var protocol = fileEvent.Protocol?.ToLowerInvariant();
        return protocol switch
        {
            "local" => DeleteLocalAsync(fileEvent.Metadata.SourcePath),
            "sftp" => DeleteRemoteAsync(fileEvent, isSftp: true, ct),
            "ftp" => DeleteRemoteAsync(fileEvent, isSftp: false, ct),
            _ => Task.CompletedTask
        };
    }

    private Task DeleteLocalAsync(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
                _logger.LogDebug("Deleted local source file {Path}", path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting local source file {Path}", path);
        }
        return Task.CompletedTask;
    }

    private async Task DeleteRemoteAsync(FileEvent fileEvent, bool isSftp, CancellationToken ct)
    {
        if (!TryParseRemoteFile(fileEvent.Metadata.SourcePath, isSftp, out var host, out var port, out var remotePath)) return;
        if (isSftp)
        {
            await DeleteSftpAsync(host, port, remotePath, ct).ConfigureAwait(false);
        }
        else
        {
            await DeleteFtpAsync(host, port, remotePath, ct).ConfigureAwait(false);
        }
    }

    private bool TryParseRemoteFile(string? sourcePath, bool isSftp, out string host, out int port, out string remotePath)
    {
        host = string.Empty;
        port = 0;
        remotePath = string.Empty;
        // Not Uri: its AbsolutePath is percent-encoded, so a name with a space would miss the real file.
        if (!ProtocolIdentity.TryParseRemoteKey(sourcePath, out _, out host, out port, out remotePath)) return false;
        if (port <= 0)
        {
            port = isSftp ? 22 : 21;
        }
        return true;
    }

    private async Task DeleteSftpAsync(string host, int port, string remotePath, CancellationToken ct)
    {
        var src = _remoteSources.CurrentValue.Sftp.FirstOrDefault(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && s.Port == port && remotePath.StartsWith(s.RemotePath, StringComparison.OrdinalIgnoreCase));
        if (src is null) return;
        try
        {
            var password = await _secretResolver.ResolveSecretAsync(src.PasswordSecretRef, ct).ConfigureAwait(false);
            await using var client = new Infrastructure.Remote.SftpRemoteFileClient(
                logger: sftpClientLogger,
                host: src.Host,
                port: src.Port,
                username: src.Username ?? string.Empty,
                password,
                null,
                null,
                hostKeyFingerprints: src.AllHostKeyFingerprints(),
                strictHostKey: src.StrictHostKey
            );
            await client.ConnectAsync(ct).ConfigureAwait(false);
            await client.DeleteAsync(remotePath, ct).ConfigureAwait(false);
            _logger.LogDebug("Deleted remote SFTP file {Path}", remotePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting remote SFTP file {Path}", remotePath);
        }
    }

    private async Task DeleteFtpAsync(string host, int port, string remotePath, CancellationToken ct)
    {
        var src = _remoteSources.CurrentValue.Ftp.FirstOrDefault(s => s.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && s.Port == port && remotePath.StartsWith(s.RemotePath, StringComparison.OrdinalIgnoreCase));
        if (src is null) return;
        try
        {
            var password = await _secretResolver.ResolveSecretAsync(src.PasswordSecretRef, ct).ConfigureAwait(false);
            await using IRemoteFileClient ftpClient = _ftpClientFactory?.Create(src.Host, src.Port, src.Username, password, src.Passive, src.AllowInvalidCertificate)
                ?? new Infrastructure.Remote.FtpRemoteFileClient(
                    logger: ftpClientLogger,
                    host: src.Host,
                    port: src.Port,
                    username: src.Username,
                    password: password,
                    passive: src.Passive,
                    allowInvalidCertificate: src.AllowInvalidCertificate
                );
            await ftpClient.ConnectAsync(ct).ConfigureAwait(false);
            await ftpClient.DeleteAsync(remotePath, ct).ConfigureAwait(false);
            _logger.LogDebug("Deleted remote FTP file {Path}", remotePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting remote FTP file {Path}", remotePath);
        }
    }
}
