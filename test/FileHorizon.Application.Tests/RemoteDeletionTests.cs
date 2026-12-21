using FileHorizon.Application.Configuration;
using Xunit;

namespace FileHorizon.Application.Tests;

/// <summary>
/// Defaults for remote delete-after-transfer. The FTP delete path is exercised end to end in
/// <see cref="FileProcessingOrchestratorFtpTests"/>.
/// </summary>
public class RemoteDeletionTests
{
    [Fact]
    public void DeleteAfterTransfer_flag_present_on_options_defaults_false()
    {
        var ftp = new FtpSourceOptions();
        var sftp = new SftpSourceOptions();
        Assert.False(ftp.DeleteAfterTransfer);
        Assert.False(sftp.DeleteAfterTransfer);
    }
}
