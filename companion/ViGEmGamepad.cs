using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MobKeyCompanion
{
    public static class ViGEmGamepad
    {
        private static readonly Guid GuidDevInterfaceBusEnumViGEm =
            new Guid("96E42B22-F5E9-42F8-B043-ED0F932F014F");

        private const uint VIGEM_COMMON_VERSION = 0x0001;
        private const uint VIGEM_TARGET_XBOX360_WIRED = 0;

        private const uint IOCTL_VIGEM_PLUGIN_TARGET = 0x002AA004;
        private const uint IOCTL_VIGEM_UNPLUG_TARGET = 0x002AA008;
        private const uint IOCTL_VIGEM_CHECK_VERSION = 0x002AA00C;
        private const uint IOCTL_XUSB_SUBMIT_REPORT = 0x002AA80C;

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        private static readonly object _lock = new object();
        private static SafeFileHandle _busHandle;
        private static bool _pluggedIn;
        private static uint _serialNo = 1;

        internal static Action<ushort, byte, byte, short, short, short, short> TestReportSink;
        internal static Action<bool> TestEnableSink;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VIGEM_CHECK_VERSION
        {
            public uint Size;
            public uint Version;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VIGEM_PLUGIN_TARGET
        {
            public uint Size;
            public uint SerialNo;
            public uint TargetType;
            public ushort VendorId;
            public ushort ProductId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VIGEM_UNPLUG_TARGET
        {
            public uint Size;
            public uint SerialNo;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct XUSB_SUBMIT_REPORT
        {
            public uint Size;
            public uint SerialNo;
            public ushort Buttons;
            public byte LeftTrigger;
            public byte RightTrigger;
            public short ThumbLX;
            public short ThumbLY;
            public short ThumbRX;
            public short ThumbRY;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(
            ref Guid classGuid,
            IntPtr enumerator,
            IntPtr hwndParent,
            uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet,
            IntPtr deviceInfoData,
            ref Guid interfaceClassGuid,
            uint memberIndex,
            ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(
            IntPtr deviceInfoSet,
            ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
            IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize,
            out uint requiredSize,
            IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            uint nInBufferSize,
            IntPtr lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        public static bool IsDriverInstalled()
        {
            return !string.IsNullOrEmpty(FindViGEmDevicePath());
        }

        public static bool IsPluggedIn
        {
            get
            {
                lock (_lock)
                {
                    return _pluggedIn && _busHandle != null && !_busHandle.IsInvalid && !_busHandle.IsClosed;
                }
            }
        }

        public static bool SetEnabled(bool enabled)
        {
            Action<bool> enableSink = TestEnableSink;
            if (enableSink != null)
            {
                enableSink(enabled);
                return true;
            }

            if (enabled)
            {
                return EnsurePluggedIn();
            }

            Unplug();
            return true;
        }

        public static bool SubmitReport(
            ushort buttons,
            byte leftTrigger,
            byte rightTrigger,
            short thumbLX,
            short thumbLY,
            short thumbRX,
            short thumbRY)
        {
            Action<ushort, byte, byte, short, short, short, short> sink = TestReportSink;
            if (sink != null)
            {
                sink(buttons, leftTrigger, rightTrigger, thumbLX, thumbLY, thumbRX, thumbRY);
                return true;
            }

            lock (_lock)
            {
                if (!EnsurePluggedInLocked())
                {
                    return false;
                }

                var report = new XUSB_SUBMIT_REPORT
                {
                    Size = (uint)Marshal.SizeOf(typeof(XUSB_SUBMIT_REPORT)),
                    SerialNo = _serialNo,
                    Buttons = buttons,
                    LeftTrigger = leftTrigger,
                    RightTrigger = rightTrigger,
                    ThumbLX = thumbLX,
                    ThumbLY = thumbLY,
                    ThumbRX = thumbRX,
                    ThumbRY = thumbRY
                };

                if (!SendIoctl(_busHandle, IOCTL_XUSB_SUBMIT_REPORT, report))
                {
                    CloseLocked();
                    return false;
                }

                return true;
            }
        }

        public static void Unplug()
        {
            lock (_lock)
            {
                if (_busHandle != null && !_busHandle.IsInvalid && !_busHandle.IsClosed && _pluggedIn)
                {
                    var zero = new XUSB_SUBMIT_REPORT
                    {
                        Size = (uint)Marshal.SizeOf(typeof(XUSB_SUBMIT_REPORT)),
                        SerialNo = _serialNo
                    };
                    SendIoctl(_busHandle, IOCTL_XUSB_SUBMIT_REPORT, zero);

                    var unplug = new VIGEM_UNPLUG_TARGET
                    {
                        Size = (uint)Marshal.SizeOf(typeof(VIGEM_UNPLUG_TARGET)),
                        SerialNo = _serialNo
                    };
                    SendIoctl(_busHandle, IOCTL_VIGEM_UNPLUG_TARGET, unplug);
                }

                CloseLocked();
            }
        }

        public static void Shutdown()
        {
            Unplug();
        }

        private static bool EnsurePluggedIn()
        {
            lock (_lock)
            {
                return EnsurePluggedInLocked();
            }
        }

        private static bool EnsurePluggedInLocked()
        {
            if (_pluggedIn && _busHandle != null && !_busHandle.IsInvalid && !_busHandle.IsClosed)
            {
                return true;
            }

            CloseLocked();

            string path = FindViGEmDevicePath();
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            SafeFileHandle handle = CreateFile(
                path,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (handle == null || handle.IsInvalid)
            {
                if (handle != null) handle.Dispose();
                return false;
            }

            var ver = new VIGEM_CHECK_VERSION
            {
                Size = (uint)Marshal.SizeOf(typeof(VIGEM_CHECK_VERSION)),
                Version = VIGEM_COMMON_VERSION
            };

            if (!SendIoctl(handle, IOCTL_VIGEM_CHECK_VERSION, ver))
            {
                handle.Dispose();
                return false;
            }

            var plugin = new VIGEM_PLUGIN_TARGET
            {
                Size = (uint)Marshal.SizeOf(typeof(VIGEM_PLUGIN_TARGET)),
                SerialNo = _serialNo,
                TargetType = VIGEM_TARGET_XBOX360_WIRED,
                VendorId = 0x045E,
                ProductId = 0x028E
            };

            if (!SendIoctl(handle, IOCTL_VIGEM_PLUGIN_TARGET, plugin))
            {
                handle.Dispose();
                return false;
            }

            _busHandle = handle;
            _pluggedIn = true;
            return true;
        }

        private static void CloseLocked()
        {
            _pluggedIn = false;
            if (_busHandle != null)
            {
                try
                {
                    if (!_busHandle.IsClosed)
                    {
                        _busHandle.Dispose();
                    }
                }
                catch { }
                _busHandle = null;
            }
        }

        private static bool SendIoctl<T>(SafeFileHandle handle, uint ioctl, T payload) where T : struct
        {
            int size = Marshal.SizeOf(typeof(T));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(payload, ptr, false);
                uint bytesReturned;
                return DeviceIoControl(handle, ioctl, ptr, (uint)size, IntPtr.Zero, 0, out bytesReturned, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static string FindViGEmDevicePath()
        {
            Guid guid = GuidDevInterfaceBusEnumViGEm;
            IntPtr devInfo = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            {
                return null;
            }

            try
            {
                var ifaceData = new SP_DEVICE_INTERFACE_DATA();
                ifaceData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));

                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, 0, ref ifaceData))
                {
                    return null;
                }

                uint requiredSize;
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, IntPtr.Zero, 0, out requiredSize, IntPtr.Zero);
                if (requiredSize <= 4)
                {
                    return null;
                }

                IntPtr detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA.cbSize is 8 on 64-bit, 6 on 32-bit Unicode
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, detailBuf, requiredSize, out requiredSize, IntPtr.Zero))
                    {
                        return null;
                    }

                    IntPtr strPtr = new IntPtr(detailBuf.ToInt64() + 4);
                    return Marshal.PtrToStringUni(strPtr);
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }
        }
    }
}
