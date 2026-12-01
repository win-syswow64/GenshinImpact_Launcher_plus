using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service;

public static class FileHashing
{
    public static bool IsMd5(string? value) => value?.Length == 32 && value.All(Uri.IsHexDigit);

    public static async Task<bool> MatchesAsync(string path, long expectedLength, string? expectedMd5,
        CancellationToken ct = default)
    {
        if (!File.Exists(path) || expectedLength < 0) return false;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                524288, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != expectedLength) return false;
            if (!IsMd5(expectedMd5)) return true;
            var hash = await Runtime.ResourceWork.HashAsync(stream, HashAlgorithmName.MD5, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash).Equals(expectedMd5, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool Matches(string path, long expectedLength, string? expectedMd5)
        => MatchesAsync(path, expectedLength, expectedMd5).GetAwaiter().GetResult();
}
