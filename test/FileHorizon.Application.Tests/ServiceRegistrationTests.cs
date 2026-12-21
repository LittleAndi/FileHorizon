using FileHorizon.Application.Abstractions;
using FileHorizon.Application.Models;
using FileHorizon.Application.Common;
using FileHorizon.Application.Configuration;
using FileHorizon.Application.Infrastructure.FileProcessing;
using FileHorizon.Application.Infrastructure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace FileHorizon.Application.Tests;

public class ServiceRegistrationTests
{
    private static ServiceProvider BuildServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        // Minimal logging for DI
        services.AddLogging(b => b.AddDebug().AddConsole());
        // Register application services
        // Register application services first then override publisher with test stub
        services.AddApplicationServices();
        services.AddSingleton<IFileContentPublisher, TestNoopFileContentPublisher>();
        // Override features to control processor selection
        services.AddSingleton<IOptions<PipelineFeaturesOptions>>(Options.Create(new PipelineFeaturesOptions
        {
            EnableLocalPoller = true
        }));
        // Provide required option types with defaults to satisfy other registrations
        services.AddSingleton<IOptions<PollingOptions>>(Options.Create(new PollingOptions()));
        services.AddSingleton<IOptions<RedisOptions>>(Options.Create(new RedisOptions()));
        services.AddSingleton<IOptions<FileSourcesOptions>>(Options.Create(new FileSourcesOptions()));
        services.AddSingleton<IOptions<DestinationsOptions>>(Options.Create(new DestinationsOptions()));
        services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(new RoutingOptions()));
        services.AddSingleton<IOptions<TransferOptions>>(Options.Create(new TransferOptions()));
        services.AddSingleton<IOptions<PipelineOptions>>(Options.Create(new PipelineOptions()));
        services.AddSingleton<IOptions<IdempotencyOptions>>(Options.Create(new IdempotencyOptions()));
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServiceProviderWithDestinationsMonitor(DestinationsOptions destinationsOptions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddLogging(b => b.AddDebug().AddConsole());
        services.AddApplicationServices();
        services.AddSingleton<IOptions<PipelineFeaturesOptions>>(Options.Create(new PipelineFeaturesOptions
        {
            EnableLocalPoller = true
        }));
        services.AddSingleton<IOptions<PollingOptions>>(Options.Create(new PollingOptions()));
        services.AddSingleton<IOptions<RedisOptions>>(Options.Create(new RedisOptions()));
        services.AddSingleton<IOptions<FileSourcesOptions>>(Options.Create(new FileSourcesOptions()));
        services.AddSingleton<IOptions<DestinationsOptions>>(Options.Create(destinationsOptions));
        services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(new RoutingOptions()));
        services.AddSingleton<IOptions<TransferOptions>>(Options.Create(new TransferOptions()));
        services.AddSingleton<IOptions<PipelineOptions>>(Options.Create(new PipelineOptions()));
        services.AddSingleton<IOptions<IdempotencyOptions>>(Options.Create(new IdempotencyOptions()));
        // Register IOptionsMonitor so the publisher factory can evaluate it
        var monitor = Substitute.For<IOptionsMonitor<DestinationsOptions>>();
        monitor.CurrentValue.Returns(destinationsOptions);
        services.AddSingleton(monitor);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServiceProviderWithIdempotency(IdempotencyOptions idempotencyOptions)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddLogging(b => b.AddDebug().AddConsole());
        services.AddApplicationServices();
        services.AddSingleton<IFileContentPublisher, TestNoopFileContentPublisher>();
        services.AddSingleton<IOptions<PipelineFeaturesOptions>>(Options.Create(new PipelineFeaturesOptions { EnableLocalPoller = true }));
        services.AddSingleton<IOptions<PollingOptions>>(Options.Create(new PollingOptions()));
        services.AddSingleton<IOptions<RedisOptions>>(Options.Create(new RedisOptions()));
        services.AddSingleton<IOptions<FileSourcesOptions>>(Options.Create(new FileSourcesOptions()));
        services.AddSingleton<IOptions<DestinationsOptions>>(Options.Create(new DestinationsOptions()));
        services.AddSingleton<IOptions<RoutingOptions>>(Options.Create(new RoutingOptions()));
        services.AddSingleton<IOptions<TransferOptions>>(Options.Create(new TransferOptions()));
        services.AddSingleton<IOptions<PipelineOptions>>(Options.Create(new PipelineOptions()));
        services.AddSingleton<IOptions<IdempotencyOptions>>(Options.Create(idempotencyOptions));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void All_content_readers_resolve_including_ftp()
    {
        using var sp = BuildServiceProvider();
        var readers = sp.GetServices<IFileContentReader>().ToList();
        Assert.Contains(readers, r => r is Infrastructure.Processing.FtpFileContentReader);
        Assert.Contains(readers, r => r is Infrastructure.Processing.SftpFileContentReader);
        Assert.NotNull(sp.GetRequiredService<IFtpClientFactory>());
    }

    [Fact]
    public void IdempotencyStore_Should_Be_InMemory_When_Nothing_Configured()
    {
        using var sp = BuildServiceProvider();
        var store = sp.GetRequiredService<IIdempotencyStore>();
        Assert.IsType<Infrastructure.Idempotency.InMemoryIdempotencyStore>(store);
    }

    [Fact]
    public void IdempotencyStore_Should_Be_FileBacked_When_DataDirectory_Set_And_Redis_Disabled()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "fh-idemp-di-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var sp = BuildServiceProviderWithIdempotency(new IdempotencyOptions { Enabled = true, DataDirectory = dataDir });
            var store = sp.GetRequiredService<IIdempotencyStore>();
            Assert.IsType<Infrastructure.Idempotency.FileBackedIdempotencyStore>(store);
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    [Fact]
    public void IdempotencyStore_Should_Record_No_Fallback_When_Nothing_Configured()
    {
        // Nothing durable was asked for, so there is no failure to report - only the absence of config.
        using var sp = BuildServiceProvider();
        Assert.IsType<Infrastructure.Idempotency.InMemoryIdempotencyStore>(sp.GetRequiredService<IIdempotencyStore>());
        Assert.Null(sp.GetRequiredService<Infrastructure.Idempotency.IdempotencyStoreDiagnostics>().Fallback);
    }

    [Fact]
    public void IdempotencyStore_Should_Record_Fallback_Cause_When_Durable_Store_Cannot_Be_Opened()
    {
        // A directory sitting where the marker file belongs fails construction identically on every
        // platform, unlike a file lock, which only Windows enforces.
        var dataDir = Path.Combine(Path.GetTempPath(), "fh-idemp-di-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dataDir, Infrastructure.Idempotency.FileBackedIdempotencyStore.DefaultFileName);
        Directory.CreateDirectory(path);
        try
        {
            using var sp = BuildServiceProviderWithIdempotency(new IdempotencyOptions { Enabled = true, DataDirectory = dataDir });

            Assert.IsType<Infrastructure.Idempotency.InMemoryIdempotencyStore>(sp.GetRequiredService<IIdempotencyStore>());

            var fallback = sp.GetRequiredService<Infrastructure.Idempotency.IdempotencyStoreDiagnostics>().Fallback;
            Assert.NotNull(fallback);
            Assert.Contains(path, fallback!.Store);
            Assert.False(string.IsNullOrWhiteSpace(fallback.Reason));
            Assert.NotNull(fallback.Hint);
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    // .NET enforces FileShare on Windows only; on Unix a second writer opens the file happily, so a lock
    // cannot be used to detect a running instance there. See the README note under seeding.
    [WindowsOnlyFact("FileShare is enforced on Windows only.")]
    public void IdempotencyStore_Should_Record_Fallback_Cause_When_Marker_File_Is_Locked()
    {
        // Reproduces "the service is still running" on Windows: the marker file is already held for
        // append with FileShare.Read, so the store cannot be constructed and the registration falls back.
        var dataDir = Path.Combine(Path.GetTempPath(), "fh-idemp-di-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, Infrastructure.Idempotency.FileBackedIdempotencyStore.DefaultFileName);
        try
        {
            using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                using var sp = BuildServiceProviderWithIdempotency(new IdempotencyOptions { Enabled = true, DataDirectory = dataDir });

                Assert.IsType<Infrastructure.Idempotency.InMemoryIdempotencyStore>(sp.GetRequiredService<IIdempotencyStore>());

                var fallback = sp.GetRequiredService<Infrastructure.Idempotency.IdempotencyStoreDiagnostics>().Fallback;
                Assert.NotNull(fallback);
                Assert.Contains(path, fallback!.Store);
            }
        }
        finally
        {
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    [Fact]
    public void IFileProcessor_Should_Be_Orchestrator_By_Default()
    {
        using var sp = BuildServiceProvider();
        var proc = sp.GetRequiredService<IFileProcessor>();
        Assert.IsType<FileProcessingOrchestrator>(proc);
    }

    [Fact]
    public void IFileContentPublisher_Should_Be_Disabled_When_ServiceBus_List_Is_Empty()
    {
        // Arrange: empty ServiceBus list – simulates omitting Destinations:ServiceBus in config
        var destinations = new DestinationsOptions { ServiceBus = [] };
        using var sp = BuildServiceProviderWithDestinationsMonitor(destinations);

        // Act: resolving should NOT throw and should return the disabled publisher
        var publisher = sp.GetRequiredService<IFileContentPublisher>();

        // Assert
        Assert.IsType<DisabledFileContentPublisher>(publisher);
    }

    [Fact]
    public void AzureBlobSink_And_BlobStorageClient_Are_Registered()
    {
        using var sp = BuildServiceProvider();
        var sinks = sp.GetServices<IFileSink>();
        Assert.Contains(sinks, s => s is Infrastructure.Processing.AzureBlobFileSink);
        var blobClient = sp.GetRequiredService<IBlobStorageClient>();
        Assert.IsType<Infrastructure.Storage.AzureBlobStorageClient>(blobClient);
    }

    // Legacy processor removed; orchestrator is the only implementation
    private sealed class TestNoopFileContentPublisher : IFileContentPublisher
    {
        public Task<Result> PublishAsync(FilePublishRequest request, CancellationToken ct) => Task.FromResult(Result.Success());
    }
}
