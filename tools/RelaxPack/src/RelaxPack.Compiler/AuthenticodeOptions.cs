using System.Diagnostics;
using RelaxPack.Core;

namespace RelaxPack.Compiler;

public sealed record AuthenticodeOptions(string SignTool, string CertificateThumbprint, string? TimestampUrl = null)
{
    internal void Sign(string package)
    {
        string tool = Path.GetFullPath(SignTool);
        Paths.NoLinks(tool);
        if (!File.Exists(tool) || !Path.GetExtension(tool).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select a trusted Windows SDK signtool.exe.");
        if (CertificateThumbprint is not { Length: 40 } || !CertificateThumbprint.All(Uri.IsHexDigit))
            throw new InvalidDataException("Use the certificate's 40-digit SHA-1 thumbprint.");

        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "sign", "/fd", "SHA256", "/sha1", CertificateThumbprint })
            start.ArgumentList.Add(argument);
        if (TimestampUrl is not null)
        {
            if (!Uri.TryCreate(TimestampUrl, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
                throw new InvalidDataException("Use an HTTP(S) RFC 3161 timestamp URL without credentials.");
            foreach (string argument in new[] { "/tr", uri.AbsoluteUri, "/td", "SHA256" })
                start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add(package);

        using var process = Process.Start(start) ?? throw new IOException("Could not start SignTool.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new IOException($"SignTool returned {process.ExitCode}.{Environment.NewLine}{output.GetAwaiter().GetResult()}{errors.GetAwaiter().GetResult()}");

    }
}
