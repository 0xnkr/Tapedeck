using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Tapedeck.Core.Services;

/// <summary>
/// ffmpeg for Macs with Apple silicon. The build YoutubeDLSharp downloads is for Intel only and starts just where
/// Rosetta 2 happens to be installed, which macOS never offers for a command line tool. This one is native.
/// </summary>
public static class MacFFmpeg
{
    // a fixed version, so the checksum can be fixed as well
    private const string URL = "https://github.com/eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-darwin-arm64.gz";
    private const string SHA256_HASH = "8923876afa8db5585022d7860ec7e589af192f441c56793971276d450ed3bbfa";

    private const uint MACH_O_64 = 0xFEEDFACF;
    private const uint MACH_O_UNIVERSAL = 0xCAFEBABE;
    private const uint CPU_ARM64 = 0x0100000C;
    private const int UNIVERSAL_ENTRY_SIZE = 20;

    // an app started from the Finder does not have these in its PATH
    private static readonly string[] PACKAGE_MANAGER_PATHS = ["/opt/homebrew/bin/ffmpeg", "/opt/local/bin/ffmpeg", "/usr/local/bin/ffmpeg"];

    public static bool IsAppleSilicon => OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64;

    /// <summary>An ffmpeg the user installed with Homebrew or MacPorts, or <c>null</c>.</summary>
    public static string? FindInstalled() =>
        OperatingSystem.IsMacOS() ? PACKAGE_MANAGER_PATHS.FirstOrDefault(p => File.Exists(p) && (!IsAppleSilicon || IsArm64(p))) : null;

    /// <summary>Whether a macOS program has code for Apple silicon, read from its header.</summary>
    public static bool IsArm64(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var header = new byte[8 + 8 * UNIVERSAL_ENTRY_SIZE];
            return IsArm64(header.AsSpan(0, file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsArm64(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8)
            return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) == MACH_O_64)
            return BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == CPU_ARM64;
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != MACH_O_UNIVERSAL)
            return false;
        // several programs in one file, listed at its beginning
        var count = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        for (var i = 0; i < count && 8 + (i + 1) * UNIVERSAL_ENTRY_SIZE <= header.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(header[(8 + i * UNIVERSAL_ENTRY_SIZE)..]) == CPU_ARM64)
                return true;
        }
        return false;
    }

    /// <summary>Downloads the native build; whatever is at the target stays until the new file is complete.</summary>
    /// <exception cref="HttpRequestException">GitHub cannot be reached.</exception>
    /// <exception cref="InvalidDataException">The download is not the expected file.</exception>
    public static async Task DownloadAsync(string target)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var packed = await http.GetByteArrayAsync(URL);
        if (!Convert.ToHexStringLower(SHA256.HashData(packed)).Equals(SHA256_HASH, StringComparison.Ordinal))
            throw new InvalidDataException("The downloaded ffmpeg does not have the expected checksum.");

        var partial = target + ".part";
        await using (var unpack = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
        await using (var file = File.Create(partial))
            await unpack.CopyToAsync(file);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                          | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.Move(partial, target, overwrite: true);
    }
}
