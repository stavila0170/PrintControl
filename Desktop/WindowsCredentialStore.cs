using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrintControl;

internal static class WindowsCredentialStore
{
    private const uint Generic = 1;
    private const uint LocalMachine = 2;
    private const int NotFound = 1168;
    private const int MaxBlobBytes = 2560;

    internal static byte[]? Read(string target)
    {
        if (!CredRead(target, Generic, 0, out var handle))
        {
            var error = Marshal.GetLastWin32Error();
            return error == NotFound ? null : throw new Win32Exception(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            if (credential.Size is <= 0 or > MaxBlobBytes) return null;
            var blob = new byte[credential.Size];
            Marshal.Copy(credential.Blob, blob, 0, blob.Length);
            return blob;
        }
        finally { CredFree(handle); }
    }

    internal static void Save(string target, byte[] blob)
    {
        if (blob.Length is <= 0 or > MaxBlobBytes)
            throw new ArgumentException(UiText.Get("Datele depășesc limita Windows pentru stocare."));
        var zeros = new byte[blob.Length];
        var buffer = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, buffer, blob.Length);
            var credential = new Credential
            {
                Type = Generic, Target = target, Persist = LocalMachine, Size = blob.Length, Blob = buffer
            };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.Copy(zeros, 0, buffer, zeros.Length);
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static void Delete(string target)
    {
        if (CredDelete(target, Generic, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != NotFound) throw new Win32Exception(error);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string Target;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int Size;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
