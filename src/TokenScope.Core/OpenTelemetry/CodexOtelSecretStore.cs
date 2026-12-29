using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace TokenScope.Core.OpenTelemetry;

public static class CodexOtelSecretStore
{
    private const int SecretByteCount = 32;
    private const int SecretCharacterCount = SecretByteCount * 2;
    private const int MaximumFileBytes = 128;

    public static async Task<string> LoadOrCreateAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The secret path must have a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);

        if (!File.Exists(fullPath))
        {
            await TryCreateAtomicallyAsync(fullPath, cancellationToken);
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await ReadAndValidateAsync(fullPath, cancellationToken);
            }
            catch (FileNotFoundException) when (attempt < 3)
            {
                await TryCreateAtomicallyAsync(fullPath, cancellationToken);
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }

        return await ReadAndValidateAsync(fullPath, cancellationToken);
    }

    private static async Task TryCreateAtomicallyAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var temporaryPath = Path.Combine(
            directory,
            "." + Path.GetFileName(fullPath) + ".tmp-" + Guid.NewGuid().ToString("N"));
        var secretBytes = RandomNumberGenerator.GetBytes(SecretByteCount);
        var secret = Convert.ToHexString(secretBytes).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(secretBytes);
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                RestrictNewFile(temporaryPath);
                var encoded = Encoding.ASCII.GetBytes(secret + "\n");
                try
                {
                    await stream.WriteAsync(encoded, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(encoded);
                }
            }

            try
            {
                File.Move(temporaryPath, fullPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                // Another process won the atomic create race. Its persisted
                // value is authoritative and is validated by the caller.
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<string> ReadAndValidateAsync(
        string fullPath,
        CancellationToken cancellationToken)
    {
        var attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The OTLP secret file must not be a reparse point.");
        }

        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        // Validate after opening without delete sharing so the checked path
        // cannot be swapped before its contents are consumed.
        ValidateFileSecurity(fullPath);
        attributes = File.GetAttributes(fullPath);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException("The OTLP secret file must not be a reparse point.");
        }

        if (stream.Length is < SecretCharacterCount or > MaximumFileBytes)
        {
            throw new InvalidDataException("The OTLP secret file has an invalid length.");
        }

        var bytes = new byte[checked((int)stream.Length)];
        try
        {
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (bytes.Any(value => value > 0x7f))
            {
                throw new InvalidDataException("The OTLP secret file is not ASCII.");
            }

            var value = Encoding.ASCII.GetString(bytes);
            if (value.EndsWith("\r\n", StringComparison.Ordinal))
            {
                value = value[..^2];
            }
            else if (value.EndsWith('\n'))
            {
                value = value[..^1];
            }

            if (value.Length != SecretCharacterCount || !value.All(Uri.IsHexDigit))
            {
                throw new InvalidDataException("The OTLP secret must be exactly 32 bytes encoded as hexadecimal.");
            }

            return value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void RestrictNewFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            RestrictWindowsFile(path);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void ValidateFileSecurity(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            ValidateWindowsFileSecurity(path);
            return;
        }

        var mode = File.GetUnixFileMode(path);
        const UnixFileMode forbidden =
            UnixFileMode.GroupRead
            | UnixFileMode.GroupWrite
            | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead
            | UnixFileMode.OtherWrite
            | UnixFileMode.OtherExecute;
        if ((mode & forbidden) != 0)
        {
            throw new UnauthorizedAccessException(
                "The OTLP secret file is readable or writable by group/other users.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindowsFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User
            ?? throw new UnauthorizedAccessException("The current Windows user SID is unavailable.");
        var file = new FileInfo(path);
        var security = new FileSecurity();
        // Setting the owner needs a right that a folder with "Modify" does not give, even to who owns the file already.
        // An elevated process may create files owned by the administrators: only then the owner has to change.
        if (!currentUser.Equals(FileSystemAclExtensions.GetAccessControl(file, AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier))))
        {
            security.SetOwner(currentUser);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(
            new FileSystemAccessRule(
                currentUser,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        security.AddAccessRule(
            new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        security.AddAccessRule(
            new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        FileSystemAclExtensions.SetAccessControl(file, security);
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindowsFileSecurity(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User
            ?? throw new UnauthorizedAccessException("The current Windows user SID is unavailable.");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            currentUser.Value,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value
        };
        var security = FileSystemAclExtensions.GetAccessControl(
            new FileInfo(path),
            AccessControlSections.Owner | AccessControlSections.Access);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !owner.Equals(currentUser))
        {
            throw new UnauthorizedAccessException(
                "The OTLP secret file must be owned by the current Windows user.");
        }

        if (!security.AreAccessRulesProtected)
        {
            throw new UnauthorizedAccessException(
                "The OTLP secret file must use a protected Windows access control list.");
        }

        var rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: true,
            typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow
                || rule.IdentityReference is not SecurityIdentifier sid
                || allowed.Contains(sid.Value))
            {
                continue;
            }

            const FileSystemRights sensitiveRights =
                FileSystemRights.ReadData
                | FileSystemRights.Read
                | FileSystemRights.WriteData
                | FileSystemRights.Write
                | FileSystemRights.FullControl
                | FileSystemRights.Modify;
            if ((rule.FileSystemRights & sensitiveRights) != 0)
            {
                throw new UnauthorizedAccessException(
                    "The OTLP secret file grants access to an unapproved Windows principal.");
            }
        }
    }
}
