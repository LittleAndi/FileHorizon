using FileHorizon.Application.Configuration;

namespace FileHorizon.Application.Infrastructure.Remote;

/// <summary>
/// Finds the configured FTP source a file belongs to from its identity key. The reader and the delete-after-transfer
/// path both use it, so a file is read and deleted with the same source's credentials.
/// </summary>
internal static class FtpSourceMatcher
{
    public static FtpSourceOptions? Find(IEnumerable<FtpSourceOptions> sources, string? sourceName, string host, int port, string remotePath)
    {
        // A name only counts when it also points at the key's host and port.
        var onHost = sources.Where(s => string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase) && s.Port == port).ToList();
        if (!string.IsNullOrWhiteSpace(sourceName))
        {
            var named = onHost.FirstOrDefault(s => string.Equals(s.Name, sourceName, StringComparison.OrdinalIgnoreCase));
            if (named is not null) return named;
        }
        // Several sources can share a host; the one with the longest matching RemotePath is the most specific.
        return onHost
            .Where(s => IsUnder(remotePath, s.RemotePath))
            .OrderByDescending(s => (s.RemotePath ?? "/").TrimEnd('/').Length)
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
}
