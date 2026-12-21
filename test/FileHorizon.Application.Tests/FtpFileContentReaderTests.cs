using System.Text;
using FileHorizon.Application.Abstractions;
using FileHorizon.Application.Configuration;
using FileHorizon.Application.Infrastructure.Processing;
using FileHorizon.Application.Models;
using FileHorizon.Application.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FileHorizon.Application.Tests;

public sealed class FtpFileContentReaderTests
{
    internal sealed class ScriptedFtpClient(byte[] data, bool missing = false) : IFtpFileClient
    {
        public string? OpenedPath { get; private set; }
        public string? InfoPath { get; private set; }
        public string? DeletedPath { get; private set; }
        public bool Connected { get; private set; }
        public bool Disposed { get; private set; }
        public List<string> Events { get; } = [];
        public string Host => "fake";
        public int Port => 21;
        public Task ConnectAsync(CancellationToken ct) { Connected = true; return Task.CompletedTask; }
        public IAsyncEnumerable<IRemoteFileInfo> ListFilesAsync(string path, bool recursive, string pattern, CancellationToken ct) => throw new NotSupportedException();
        public Task<IRemoteFileInfo?> GetFileInfoAsync(string fullPath, CancellationToken ct)
        {
            InfoPath = fullPath;
            return Task.FromResult<IRemoteFileInfo?>(missing ? null : new Info(fullPath, data.Length));
        }
        public Task DeleteAsync(string fullPath, CancellationToken ct) { DeletedPath = fullPath; Events.Add("delete"); return Task.CompletedTask; }
        public Task<Stream> OpenReadAsync(string fullPath, CancellationToken ct)
        {
            OpenedPath = fullPath;
            if (missing) throw new IOException("550 No such file");
            return Task.FromResult<Stream>(new MemoryStream(data, writable: false));
        }
        public ValueTask DisposeAsync() { Disposed = true; Events.Add("client-disposed"); return ValueTask.CompletedTask; }
        private sealed record Info(string FullPath, long Size) : IRemoteFileInfo
        {
            public string Name => System.IO.Path.GetFileName(FullPath);
            public DateTimeOffset LastWriteTimeUtc => new(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
            public bool IsDirectory => false;
        }
    }

    internal sealed class ScriptedFtpFactory(ScriptedFtpClient client) : IFtpClientFactory
    {
        public string? Host { get; private set; }
        public int Port { get; private set; }
        public string? Username { get; private set; }
        public string? Password { get; private set; }
        public bool Passive { get; private set; }
        public bool AllowInvalidCertificate { get; private set; }
        public int Created { get; private set; }
        public IFtpFileClient Create(string host, int port, string? username, string? password, bool passive, bool allowInvalidCertificate)
        {
            Created++; Host = host; Port = port; Username = username; Password = password; Passive = passive; AllowInvalidCertificate = allowInvalidCertificate;
            return client;
        }
    }

    private static FtpFileContentReader NewReader(IFtpClientFactory factory, RemoteFileSourcesOptions? options = null, ISecretResolver? secrets = null) =>
        new(NullLogger<FtpFileContentReader>.Instance, factory, new OptionsMonitorStub<RemoteFileSourcesOptions>(options ?? new RemoteFileSourcesOptions()), secrets ?? Substitute.For<ISecretResolver>());

    [Theory]
    [InlineData("/in/plain.txt")]
    [InlineData("/in/my file.txt")]
    [InlineData("/in/order#1.txt")]
    [InlineData("/in/what?.txt")]
    [InlineData("/in/a%20b.txt")]
    [InlineData("/in/åäö.txt")]
    public async Task OpenRead_and_GetAttributes_use_the_raw_remote_path(string remotePath)
    {
        var client = new ScriptedFtpClient(Encoding.UTF8.GetBytes("abc"));
        var factory = new ScriptedFtpFactory(client);
        var reader = NewReader(factory);
        var key = Common.ProtocolIdentity.BuildKey(Common.ProtocolType.Ftp, "h", 2121, remotePath);
        var file = new FileReference("ftp", null, null, key, null);

        var open = await reader.OpenReadAsync(file, CancellationToken.None);
        Assert.True(open.IsSuccess);
        using (var s = open.Value!)
        {
            var buf = new byte[3];
            Assert.Equal(3, await s.ReadAsync(buf));
            Assert.Equal("abc", Encoding.UTF8.GetString(buf));
        }
        Assert.Equal(remotePath, client.OpenedPath);
        Assert.Equal("h", factory.Host);
        Assert.Equal(2121, factory.Port);

        var attrs = await reader.GetAttributesAsync(file, CancellationToken.None);
        Assert.True(attrs.IsSuccess);
        Assert.Equal(3, attrs.Value!.Size);
        Assert.Equal(remotePath, client.InfoPath);
    }

    [Fact]
    public async Task OpenRead_defaults_to_port_21_when_key_has_no_port()
    {
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h/in/a b.txt", null), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();
        Assert.Equal(21, factory.Port);
    }

    [Fact]
    public async Task Connection_stays_open_until_the_stream_is_disposed()
    {
        var client = new ScriptedFtpClient([1, 2]);
        var open = await NewReader(new ScriptedFtpFactory(client)).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", null), CancellationToken.None);
        Assert.True(open.IsSuccess);
        Assert.True(client.Connected);
        Assert.False(client.Disposed);

        await open.Value!.DisposeAsync();

        Assert.True(client.Disposed);
    }

    [Fact]
    public async Task Disposing_the_stream_repeatedly_closes_the_connection_once()
    {
        var client = new ScriptedFtpClient([1, 2]);
        var open = await NewReader(new ScriptedFtpFactory(client)).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", null), CancellationToken.None);
        var stream = open.Value!;

        await stream.DisposeAsync();
        await stream.DisposeAsync();
        stream.Dispose();

        Assert.Single(client.Events, "client-disposed");
    }

    [Fact]
    public async Task A_source_name_that_points_at_another_host_is_not_used()
    {
        var options = new RemoteFileSourcesOptions { Ftp = [new FtpSourceOptions { Name = "up", Host = "other", Port = 21, RemotePath = "/in", Username = "ftpuser" }] };
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory, options).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", "up"), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();
        Assert.Equal("h", factory.Host);
        Assert.Null(factory.Username);
    }

    [Fact]
    public async Task GetAttributes_closes_the_connection()
    {
        var client = new ScriptedFtpClient([1, 2]);
        var attrs = await NewReader(new ScriptedFtpFactory(client)).GetAttributesAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", null), CancellationToken.None);
        Assert.True(attrs.IsSuccess);
        Assert.True(client.Disposed);
    }

    [Fact]
    public async Task Missing_file_fails_cleanly_and_closes_the_connection()
    {
        var client = new ScriptedFtpClient([], missing: true);
        var reader = NewReader(new ScriptedFtpFactory(client));
        var file = new FileReference("ftp", null, null, "ftp://h:21/in/gone.bin", null);

        var open = await reader.OpenReadAsync(file, CancellationToken.None);
        Assert.False(open.IsSuccess);
        Assert.True(client.Disposed);

        var attrs = await reader.GetAttributesAsync(file, CancellationToken.None);
        Assert.False(attrs.IsSuccess);
    }

    [Fact]
    public async Task Uses_the_matching_source_credentials_and_resolves_the_secret()
    {
        var secrets = Substitute.For<ISecretResolver>();
        secrets.ResolveSecretAsync("secrets:ftp-pass", Arg.Any<CancellationToken>()).Returns("s3cret");
        var options = new RemoteFileSourcesOptions
        {
            Ftp =
            [
                new FtpSourceOptions { Name = "other", Host = "h", Port = 21, RemotePath = "/other", Username = "wrong" },
                new FtpSourceOptions { Name = "up", Host = "H", Port = 21, RemotePath = "/in", Username = "ftpuser", PasswordSecretRef = "secrets:ftp-pass", Passive = false, AllowInvalidCertificate = true }
            ]
        };
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory, options, secrets).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/sub/a.bin", null), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();

        Assert.Equal("ftpuser", factory.Username);
        Assert.Equal("s3cret", factory.Password);
        Assert.False(factory.Passive);
        Assert.True(factory.AllowInvalidCertificate);
    }

    [Theory]
    [InlineData("/inbox/a.bin")]
    [InlineData("/incoming/a.bin")]
    public async Task A_sibling_directory_does_not_match_a_source_by_string_prefix(string remotePath)
    {
        var options = new RemoteFileSourcesOptions { Ftp = [new FtpSourceOptions { Name = "up", Host = "h", Port = 21, RemotePath = "/in", Username = "ftpuser" }] };
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory, options).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21" + remotePath, null), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();
        Assert.Null(factory.Username);
    }

    [Fact]
    public async Task An_unknown_source_name_falls_back_to_host_port_and_path()
    {
        var options = new RemoteFileSourcesOptions { Ftp = [new FtpSourceOptions { Name = "up", Host = "h", Port = 21, RemotePath = "/in", Username = "ftpuser" }] };
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory, options).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", "renamed"), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();
        Assert.Equal("ftpuser", factory.Username);
    }

    [Fact]
    public async Task Falls_back_to_anonymous_when_no_source_matches()
    {
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([1]));
        var open = await NewReader(factory).OpenReadAsync(new FileReference("ftp", null, null, "ftp://h:21/in/a.bin", null), CancellationToken.None);
        Assert.True(open.IsSuccess);
        await open.Value!.DisposeAsync();
        Assert.Null(factory.Username);
        Assert.Null(factory.Password);
    }

    [Fact]
    public async Task Rejects_non_ftp_scheme_and_malformed_keys()
    {
        var factory = new ScriptedFtpFactory(new ScriptedFtpClient([]));
        var reader = NewReader(factory);
        Assert.False((await reader.OpenReadAsync(new FileReference("sftp", null, null, "sftp://h/a", null), CancellationToken.None)).IsSuccess);
        Assert.False((await reader.OpenReadAsync(new FileReference("ftp", null, null, "not-a-key", null), CancellationToken.None)).IsSuccess);
        Assert.Equal(0, factory.Created);
    }
}
