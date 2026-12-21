using FileHorizon.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace FileHorizon.Application.Infrastructure.Remote;

public sealed class FtpClientFactory(ILoggerFactory loggerFactory) : IFtpClientFactory
{
    public IFtpFileClient Create(string host, int port, string? username, string? password, bool passive, bool allowInvalidCertificate) =>
        new FtpRemoteFileClient(loggerFactory.CreateLogger<FtpRemoteFileClient>(), host, port, username, password, passive, allowInvalidCertificate);
}
