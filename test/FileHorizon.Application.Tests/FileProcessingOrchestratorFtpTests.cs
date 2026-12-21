using System.Text;
using FileHorizon.Application.Abstractions;
using FileHorizon.Application.Common;
using FileHorizon.Application.Configuration;
using FileHorizon.Application.Infrastructure.FileProcessing;
using FileHorizon.Application.Infrastructure.Processing;
using FileHorizon.Application.Models;
using FileHorizon.Application.Tests.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using static FileHorizon.Application.Tests.FtpFileContentReaderTests;

namespace FileHorizon.Application.Tests;

/// <summary>FTP event to local destination through the real orchestrator, reader and sink; only the FTP connection is faked.</summary>
public sealed class FileProcessingOrchestratorFtpTests : IDisposable
{
    private readonly string _destRoot = Path.Combine(Path.GetTempPath(), "orchestrator-ftp-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_destRoot, true); } catch { }
    }

    private FileProcessingOrchestrator Build(ScriptedFtpFactory factory, bool deleteAfterTransfer)
    {
        var routing = new RoutingOptions
        {
            Rules = [new RoutingRuleOptions { Name = "ftp", Protocol = "ftp", Destinations = ["OutboxA"], Overwrite = true, RenamePattern = "{fileName}" }]
        };
        var destinations = new DestinationsOptions { Local = [new LocalDestinationOptions { Name = "OutboxA", RootPath = _destRoot }] };
        var remote = new RemoteFileSourcesOptions
        {
            Ftp = [new FtpSourceOptions { Name = "up", Host = "ftp.example.com", Port = 21, RemotePath = "/in", Username = "u", DeleteAfterTransfer = deleteAfterTransfer }]
        };
        var remoteMonitor = new OptionsMonitorStub<RemoteFileSourcesOptions>(remote);
        var secrets = Substitute.For<ISecretResolver>();
        return new FileProcessingOrchestrator(
            router: new SimpleFileRouter(new OptionsMonitorStub<RoutingOptions>(routing), new OptionsMonitorStub<DestinationsOptions>(destinations), NullLogger<SimpleFileRouter>.Instance),
            readers: [new FtpFileContentReader(NullLogger<FtpFileContentReader>.Instance, factory, remoteMonitor, secrets)],
            sinks: [new LocalFileSink(NullLogger<LocalFileSink>.Instance)],
            destinations: new OptionsMonitorStub<DestinationsOptions>(destinations),
            idempotencyOptions: new OptionsMonitorStub<IdempotencyOptions>(new IdempotencyOptions { Enabled = false }),
            remoteSources: remoteMonitor,
            idempotencyStore: new Infrastructure.Idempotency.InMemoryIdempotencyStore(),
            sftpFactory: Substitute.For<ISftpClientFactory>(),
            secretResolver: secrets,
            sftpClientLogger: NullLogger<Infrastructure.Remote.SftpRemoteFileClient>.Instance,
            ftpClientLogger: NullLogger<Infrastructure.Remote.FtpRemoteFileClient>.Instance,
            publisher: Substitute.For<IFileContentPublisher>(),
            fileTypeDetector: new ExtensionFileTypeDetector(),
            logger: NullLogger<FileProcessingOrchestrator>.Instance,
            ftpClientFactory: factory);
    }

    private static FileEvent Event(string remotePath, bool delete) => new(
        Id: Guid.NewGuid().ToString("N"),
        Metadata: new FileMetadata(ProtocolIdentity.BuildKey(ProtocolType.Ftp, "ftp.example.com", 21, remotePath), 11, DateTimeOffset.UtcNow, "none", null),
        DiscoveredAtUtc: DateTimeOffset.UtcNow,
        Protocol: "ftp",
        DestinationPath: string.Empty,
        DeleteAfterTransfer: delete);

    [Fact]
    public async Task Ftp_event_is_transferred_to_a_local_destination()
    {
        var client = new ScriptedFtpClient(Encoding.UTF8.GetBytes("hello world"));
        var orchestrator = Build(new ScriptedFtpFactory(client), deleteAfterTransfer: false);

        var res = await orchestrator.ProcessAsync(Event("/in/my file #1.txt", delete: false), CancellationToken.None);

        Assert.True(res.IsSuccess, res.IsSuccess ? null : res.Error.ToString());
        Assert.Equal("/in/my file #1.txt", client.OpenedPath);
        Assert.Equal("hello world", await File.ReadAllTextAsync(Path.Combine(_destRoot, "my file #1.txt")));
        Assert.Null(client.DeletedPath);
    }

    [Fact]
    public async Task DeleteAfterTransfer_deletes_the_source_after_the_read_connection_is_closed()
    {
        var client = new ScriptedFtpClient(Encoding.UTF8.GetBytes("hello world"));
        var orchestrator = Build(new ScriptedFtpFactory(client), deleteAfterTransfer: true);

        var res = await orchestrator.ProcessAsync(Event("/in/a b.txt", delete: true), CancellationToken.None);

        Assert.True(res.IsSuccess);
        Assert.Equal("/in/a b.txt", client.DeletedPath);
        Assert.Equal("client-disposed", client.Events[0]);
        Assert.Contains("delete", client.Events);
    }

    [Fact]
    public async Task A_missing_ftp_file_fails_and_is_not_deleted()
    {
        var client = new ScriptedFtpClient([], missing: true);
        var orchestrator = Build(new ScriptedFtpFactory(client), deleteAfterTransfer: true);

        var res = await orchestrator.ProcessAsync(Event("/in/gone.txt", delete: true), CancellationToken.None);

        Assert.False(res.IsSuccess);
        Assert.Null(client.DeletedPath);
    }
}
