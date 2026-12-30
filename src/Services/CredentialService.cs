using System.Runtime.InteropServices;

namespace Crontab.Services;

public interface ICredentialService
{
    void StorePassword(string username, string password);
    string? GetPassword(string username);
    bool RemovePassword(string username);
    bool HasStoredPassword(string username);
}

public class CredentialService : ICredentialService
{
    private const string LegacyTargetName = "Crontab_TaskScheduler";
    private const string TargetNamePrefix = "Crontab_TaskScheduler:";

    private static string GetTargetName(string username) => $"{TargetNamePrefix}{username}";

    public void StorePassword(string username, string password)
    {
        var targetName = GetTargetName(username);
        var credential = new CREDENTIAL
        {
            Type = CRED_TYPE.GENERIC,
            TargetName = targetName,
            UserName = username,
            CredentialBlob = Marshal.StringToCoTaskMemUni(password),
            CredentialBlobSize = (uint)(password.Length * 2), // Unicode = 2 bytes per char
            Persist = CRED_PERSIST.LOCAL_MACHINE,
            AttributeCount = 0,
            Attributes = IntPtr.Zero,
            Comment = null,
            TargetAlias = null
        };

        try
        {
            if (!CredWrite(ref credential, 0))
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to write credential. Error code: {error}");
            }
        }
        finally
        {
            if (credential.CredentialBlob != IntPtr.Zero)
            {
                Marshal.ZeroFreeCoTaskMemUnicode(credential.CredentialBlob);
            }
        }
    }

    public string? GetPassword(string username)
    {
        var password = ReadPasswordFromTarget(GetTargetName(username), username);
        if (password != null)
        {
            return password;
        }

        // Seamless migration from legacy single-target credential
        var legacyPassword = ReadPasswordFromTarget(LegacyTargetName, username);
        if (legacyPassword != null)
        {
            try
            {
                StorePassword(username, legacyPassword);
                CredDelete(LegacyTargetName, CRED_TYPE.GENERIC, 0);
            }
            catch
            {
                // Return the password even if migration fails
            }

            return legacyPassword;
        }

        return null;
    }

    private static string? ReadPasswordFromTarget(string targetName, string username)
    {
        IntPtr credPtr = IntPtr.Zero;
        try
        {
            if (CredRead(targetName, CRED_TYPE.GENERIC, 0, out credPtr))
            {
                var credential = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
                if (string.Equals(credential.UserName, username, StringComparison.OrdinalIgnoreCase) &&
                    credential.CredentialBlobSize > 0)
                {
                    return Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
                }
            }
            return null;
        }
        finally
        {
            if (credPtr != IntPtr.Zero)
            {
                CredFree(credPtr);
            }
        }
    }

    public bool RemovePassword(string username)
    {
        var deletedPerUser = CredDelete(GetTargetName(username), CRED_TYPE.GENERIC, 0);
        var deletedLegacy = CredDelete(LegacyTargetName, CRED_TYPE.GENERIC, 0);
        return deletedPerUser || deletedLegacy;
    }

    public bool HasStoredPassword(string username)
    {
        IntPtr credPtr = IntPtr.Zero;
        try
        {
            return CredRead(GetTargetName(username), CRED_TYPE.GENERIC, 0, out credPtr);
        }
        finally
        {
            if (credPtr != IntPtr.Zero)
            {
                CredFree(credPtr);
            }
        }
    }

    #region P/Invoke Declarations

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(
        string target,
        CRED_TYPE type,
        int reservedFlag,
        out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(
        [In] ref CREDENTIAL userCredential,
        uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(
        string target,
        CRED_TYPE type,
        int reservedFlag);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public CRED_TYPE Type;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public CRED_PERSIST Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? UserName;
    }

    private enum CRED_TYPE : uint
    {
        GENERIC = 1,
        DOMAIN_PASSWORD = 2,
        DOMAIN_CERTIFICATE = 3,
        DOMAIN_VISIBLE_PASSWORD = 4,
        GENERIC_CERTIFICATE = 5,
        DOMAIN_EXTENDED = 6,
        MAXIMUM = 7,
        MAXIMUM_EX = 1007
    }

    private enum CRED_PERSIST : uint
    {
        SESSION = 1,
        LOCAL_MACHINE = 2,
        ENTERPRISE = 3
    }

    #endregion
}
