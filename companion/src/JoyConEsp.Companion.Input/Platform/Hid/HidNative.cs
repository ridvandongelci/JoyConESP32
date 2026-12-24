using System.Runtime.InteropServices;

namespace JoyConEsp.Companion.Input.Platform.Hid;

[StructLayout(LayoutKind.Sequential)]
internal struct HIDD_ATTRIBUTES
{
    public uint Size;
    public ushort VendorID;
    public ushort ProductID;
    public ushort VersionNumber;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HIDP_CAPS
{
    public ushort Usage;
    public ushort UsagePage;
    public ushort InputReportByteLength;
    public ushort OutputReportByteLength;
    public ushort FeatureReportByteLength;
    public fixed ushort Reserved[17];
    public ushort NumberLinkCollectionNodes;
    public ushort NumberInputButtonCaps;
    public ushort NumberInputValueCaps;
    public ushort NumberInputDataIndices;
    public ushort NumberOutputButtonCaps;
    public ushort NumberOutputValueCaps;
    public ushort NumberOutputDataIndices;
    public ushort NumberFeatureButtonCaps;
    public ushort NumberFeatureValueCaps;
    public ushort NumberFeatureDataIndices;
}

/// <summary>HIDP_VALUE_CAPS (72 bytes). Only the fields used here are named.</summary>
[StructLayout(LayoutKind.Explicit, Size = 72)]
internal struct HIDP_VALUE_CAPS
{
    [FieldOffset(0)] public ushort UsagePage;
    [FieldOffset(2)] public byte ReportID;
    [FieldOffset(12)] public byte IsRange;
    [FieldOffset(16)] public byte HasNull;
    [FieldOffset(18)] public ushort BitSize;
    [FieldOffset(20)] public ushort ReportCount;
    [FieldOffset(40)] public int LogicalMin;
    [FieldOffset(44)] public int LogicalMax;
    [FieldOffset(56)] public ushort UsageMin; // NotRange.Usage when IsRange == 0
    [FieldOffset(58)] public ushort UsageMax;
}

[StructLayout(LayoutKind.Sequential)]
internal struct OVERLAPPED
{
    public nuint Internal;
    public nuint InternalHigh;
    public uint Offset;
    public uint OffsetHigh;
    public nint hEvent;
}

internal static unsafe partial class HidNative
{
    public const int HIDP_STATUS_SUCCESS = 0x00110000;
    public const int HidP_Input = 0;
    public const ushort UsagePageGenericDesktop = 0x01;
    public const ushort UsagePageButton = 0x09;
    public const ushort UsagePageSimulation = 0x02;
    public const ushort UsageRudder = 0xBA, UsageThrottle = 0xBB, UsageAccelerator = 0xC4, UsageBrake = 0xC5;
    public const ushort UsageJoystick = 0x04;
    public const ushort UsageGamepad = 0x05;
    public const ushort UsageX = 0x30, UsageY = 0x31, UsageZ = 0x32, UsageRx = 0x33, UsageRy = 0x34, UsageRz = 0x35, UsageSlider = 0x36, UsageDial = 0x37, UsageHat = 0x39;

    public const uint GENERIC_READ = 0x80000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const int ERROR_IO_PENDING = 997;
    public const int ERROR_OPERATION_ABORTED = 995;
    public const uint WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 0x102;
    public const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
    public const int CR_SUCCESS = 0;

    [LibraryImport("hid.dll")]
    public static partial void HidD_GetHidGuid(out Guid hidGuid);

    [LibraryImport("hid.dll")]
    public static partial byte HidD_GetAttributes(nint device, ref HIDD_ATTRIBUTES attributes);

    [LibraryImport("hid.dll")]
    public static partial byte HidD_GetPreparsedData(nint device, out nint preparsed);

    [LibraryImport("hid.dll")]
    public static partial byte HidD_FreePreparsedData(nint preparsed);

    [LibraryImport("hid.dll")]
    public static partial byte HidD_GetProductString(nint device, void* buffer, uint bufferLength);

    [LibraryImport("hid.dll")]
    public static partial int HidP_GetCaps(nint preparsed, out HIDP_CAPS caps);

    [LibraryImport("hid.dll")]
    public static partial int HidP_GetValueCaps(int reportType, HIDP_VALUE_CAPS* caps, ref ushort length, nint preparsed);

    [LibraryImport("hid.dll")]
    public static partial uint HidP_MaxUsageListLength(int reportType, ushort usagePage, nint preparsed);

    [LibraryImport("hid.dll")]
    public static partial int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, ushort* usageList,
        ref uint usageLength, nint preparsed, byte* report, uint reportLength);

    [LibraryImport("hid.dll")]
    public static partial int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint value, nint preparsed, byte* report, uint reportLength);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW")]
    public static partial int CM_Get_Device_Interface_List_Size(out uint length, in Guid interfaceClass, char* deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW")]
    public static partial int CM_Get_Device_Interface_List(in Guid interfaceClass, char* deviceId, char* buffer, uint bufferLength, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFile(string fileName, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int ReadFile(nint file, void* buffer, uint toRead, uint* read, OVERLAPPED* overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int GetOverlappedResult(nint file, OVERLAPPED* overlapped, out uint transferred, int wait);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int CancelIoEx(nint file, OVERLAPPED* overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true)]
    public static partial nint CreateEvent(nint security, int manualReset, int initialState, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    public static partial int CloseHandle(nint handle);

    public static readonly nint InvalidHandle = -1;

    /// <summary>Paths of the present HID device interfaces (empty on failure).</summary>
    public static List<string> ListHidPaths()
    {
        var result = new List<string>();
        HidD_GetHidGuid(out var guid);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_Size(out uint len, in guid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || len <= 1)
                return result;
            var buffer = new char[len];
            int cr;
            fixed (char* p = buffer) cr = CM_Get_Device_Interface_List(in guid, null, p, len, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr == 0x1A) continue; // CR_BUFFER_SMALL: a device arrived in between
            if (cr != CR_SUCCESS) return result;
            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] != '\0') continue;
                if (i > start) result.Add(new string(buffer, start, i - start));
                else break;
                start = i + 1;
            }
            return result;
        }
        return result;
    }
}
