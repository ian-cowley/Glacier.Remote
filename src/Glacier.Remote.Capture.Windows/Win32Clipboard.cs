using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Capture.Windows;

/// <summary>
/// Zero-dependency Win32 CF_UNICODETEXT clipboard reader/writer using TerraFX.Interop.Windows.
/// Uses GetClipboardSequenceNumber() as an O(1) change check (0% CPU when unchanged).
/// </summary>
[SupportedOSPlatform("windows6.1")]
public sealed unsafe class Win32Clipboard : IClipboardProvider
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    private uint _lastSequenceNumber;

    public string? TryReadTextIfChanged()
    {
        uint seq = GetClipboardSequenceNumber();
        if (seq == _lastSequenceNumber) return null;
        _lastSequenceNumber = seq;

        if (IsClipboardFormatAvailable(CF_UNICODETEXT) == FALSE) return null;
        if (OpenClipboard(HWND.NULL) == FALSE) return null;

        try
        {
            HANDLE hData = GetClipboardData(CF_UNICODETEXT);
            if (hData == HANDLE.NULL) return null;

            void* ptr = GlobalLock((HGLOBAL)hData);
            if (ptr == null) return null;

            try
            {
                return new string((char*)ptr);
            }
            finally
            {
                GlobalUnlock((HGLOBAL)hData);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public void WriteText(string text)
    {
        if (OpenClipboard(HWND.NULL) == FALSE) return;

        try
        {
            EmptyClipboard();

            nuint byteLen = (nuint)((text.Length + 1) * sizeof(char));
            HGLOBAL hGlobal = GlobalAlloc(GMEM_MOVEABLE, byteLen);
            if (hGlobal == HGLOBAL.NULL) return;

            void* dst = GlobalLock(hGlobal);
            if (dst == null)
            {
                GlobalFree(hGlobal);
                return;
            }

            try
            {
                fixed (char* src = text)
                {
                    Buffer.MemoryCopy(src, dst, (long)byteLen, (long)text.Length * sizeof(char));
                    ((char*)dst)[text.Length] = '\0';
                }
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CF_UNICODETEXT, (HANDLE)hGlobal) == HANDLE.NULL)
            {
                GlobalFree(hGlobal);
            }
            else
            {
                // Update sequence number so our own write isn't re-read as a local change
                _lastSequenceNumber = GetClipboardSequenceNumber();
            }
        }
        finally
        {
            CloseClipboard();
        }
    }
}
