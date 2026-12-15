using System;
using System.Runtime.InteropServices;

namespace ImeiStudio.Services
{
    /// <summary>
    /// Windows DPAPI (CryptProtectData / CryptUnprotectData) yardımcı sınıfı.
    /// Hassas OAuth jetonlarını yalnızca mevcut Windows kullanıcısı tarafından çözülebilecek şekilde şifreler.
    /// </summary>
    public static class DpapiHelper
    {
        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] Protect(byte[] plainBytes)
        {
            if (plainBytes == null || plainBytes.Length == 0)
            {
                return Array.Empty<byte>();
            }

            DATA_BLOB dataIn = default;
            DATA_BLOB dataOut = default;

            try
            {
                dataIn.cbData = plainBytes.Length;
                dataIn.pbData = Marshal.AllocHGlobal(plainBytes.Length);
                Marshal.Copy(plainBytes, 0, dataIn.pbData, plainBytes.Length);

                if (!CryptProtectData(ref dataIn, "RemofixToken", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out dataOut))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }

                byte[] protectedBytes = new byte[dataOut.cbData];
                Marshal.Copy(dataOut.pbData, protectedBytes, 0, dataOut.cbData);
                return protectedBytes;
            }
            finally
            {
                if (dataIn.pbData != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(dataIn.pbData);
                }
                if (dataOut.pbData != IntPtr.Zero)
                {
                    LocalFree(dataOut.pbData);
                }
            }
        }

        public static byte[] Unprotect(byte[] protectedBytes)
        {
            if (protectedBytes == null || protectedBytes.Length == 0)
            {
                return Array.Empty<byte>();
            }

            DATA_BLOB dataIn = default;
            DATA_BLOB dataOut = default;

            try
            {
                dataIn.cbData = protectedBytes.Length;
                dataIn.pbData = Marshal.AllocHGlobal(protectedBytes.Length);
                Marshal.Copy(protectedBytes, 0, dataIn.pbData, protectedBytes.Length);

                if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out dataOut))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }

                byte[] plainBytes = new byte[dataOut.cbData];
                Marshal.Copy(dataOut.pbData, plainBytes, 0, dataOut.cbData);
                return plainBytes;
            }
            finally
            {
                if (dataIn.pbData != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(dataIn.pbData);
                }
                if (dataOut.pbData != IntPtr.Zero)
                {
                    LocalFree(dataOut.pbData);
                }
            }
        }
    }
}
