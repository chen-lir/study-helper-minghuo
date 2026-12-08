using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Minghuo.Desktop.Core;

internal static partial class WindowsDataProtection
{
    private const uint UiForbidden = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        in Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        in Blob input, IntPtr description, IntPtr entropy, IntPtr reserved,
        IntPtr prompt, uint flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr data);

    public static unsafe byte[] Transform(byte[] value, bool protect)
    {
        fixed (byte* pointer = value)
        {
            var input = new Blob { Length = value.Length, Data = (IntPtr)pointer };
            bool succeeded = protect
                ? CryptProtectData(input, 0, 0, 0, 0, UiForbidden, out var output)
                : CryptUnprotectData(input, 0, 0, 0, 0, UiForbidden, out output);
            if (!succeeded)
                throw new CryptographicException("Windows could not process the installation identity.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));

            try
            {
                var result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (output.Data != IntPtr.Zero)
                {
                    if (!protect)
                        CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, output.Length));
                    LocalFree(output.Data);
                }
            }
        }
    }
}
