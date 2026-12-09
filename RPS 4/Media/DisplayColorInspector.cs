using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RPS.Media
{
    public enum HdrMode
    {
        Auto,
        Sdr,
        Hdr
    }

    public sealed class MonitorColorInfo
    {
        public string DeviceName { get; init; } = string.Empty;
        public bool IsHdrEnabled { get; init; }
        public double SdrWhiteNits { get; init; } = 203.0;
        public int BitsPerColor { get; init; } = 8;
    }

    /// <summary>
    /// Queries Windows DXGI Output6 and DisplayConfig to determine per-monitor HDR state
    /// and the Windows "SDR content brightness" white level in nits.
    /// </summary>
    public static class DisplayColorInspector
    {
        public static HdrMode ParseHdrMode(string value)
        {
            return value?.Trim().ToLowerInvariant() switch
            {
                "sdr" => HdrMode.Sdr,
                "hdr" => HdrMode.Hdr,
                _ => HdrMode.Auto
            };
        }

        public static (bool OutputHdr, double SdrWhiteNits) ResolveEffectiveHdrOutput(
            HdrMode requestedMode,
            MonitorColorInfo monitorInfo,
            double overrideSdrWhiteNits = 0)
        {
            double sdrNits = overrideSdrWhiteNits > 0
                ? Math.Clamp(overrideSdrWhiteNits, 80.0, 400.0)
                : (monitorInfo?.SdrWhiteNits > 0 ? monitorInfo.SdrWhiteNits : 203.0);

            bool outputHdr = requestedMode switch
            {
                HdrMode.Hdr => true,
                HdrMode.Sdr => false,
                _ => monitorInfo?.IsHdrEnabled ?? false
            };

            return (outputHdr, sdrNits);
        }

        public static IReadOnlyList<MonitorColorInfo> GetAllMonitorColorInfo()
        {
            var results = new List<MonitorColorInfo>();
            var sdrLevels = QuerySdrWhiteLevelsByDevice();

            try
            {
                Guid factoryGuid = typeof(IDXGIFactory1).GUID;
                if (CreateDXGIFactory1(ref factoryGuid, out IntPtr factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
                    return results;

                var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
                try
                {
                    uint adapterIdx = 0;
                    while (factory.EnumAdapters1(adapterIdx++, out IntPtr adapterPtr) == 0)
                    {
                        var adapter = (IDXGIAdapter1)Marshal.GetObjectForIUnknown(adapterPtr);
                        try
                        {
                            uint outputIdx = 0;
                            while (adapter.EnumOutputs(outputIdx++, out IntPtr outputPtr) == 0)
                            {
                                try
                                {
                                    Guid output6Guid = typeof(IDXGIOutput6).GUID;
                                    if (Marshal.QueryInterface(outputPtr, ref output6Guid, out IntPtr output6Ptr) == 0 && output6Ptr != IntPtr.Zero)
                                    {
                                        var output6 = (IDXGIOutput6)Marshal.GetObjectForIUnknown(output6Ptr);
                                        try
                                        {
                                            if (output6.GetDesc1(out DXGI_OUTPUT_DESC1 desc) == 0)
                                            {
                                                string devName = desc.DeviceName ?? string.Empty;
                                                bool isHdr = desc.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
                                                double nits = sdrLevels.TryGetValue(devName, out var s) ? s : 203.0;
                                                results.Add(new MonitorColorInfo
                                                {
                                                    DeviceName = devName,
                                                    IsHdrEnabled = isHdr,
                                                    SdrWhiteNits = nits,
                                                    BitsPerColor = (int)desc.BitsPerColor
                                                });
                                            }
                                        }
                                        finally
                                        {
                                            Marshal.ReleaseComObject(output6);
                                            Marshal.Release(output6Ptr);
                                        }
                                    }
                                }
                                finally
                                {
                                    Marshal.Release(outputPtr);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(adapter);
                            Marshal.Release(adapterPtr);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(factory);
                    Marshal.Release(factoryPtr);
                }
            }
            catch
            {
                // Fallback gracefully if DXGI is unavailable (e.g., headless/remote session)
            }

            return results;
        }

        public static MonitorColorInfo GetMonitorColorInfo(string gdiDeviceName)
        {
            var all = GetAllMonitorColorInfo();
            foreach (var info in all)
            {
                if (string.Equals(info.DeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
                    return info;
            }
            return new MonitorColorInfo { DeviceName = gdiDeviceName ?? string.Empty };
        }

        private static Dictionary<string, double> QuerySdrWhiteLevelsByDevice()
        {
            var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0)
                    return map;

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                    return map;

                for (int i = 0; i < pathCount; i++)
                {
                    var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (DisplayConfigGetDeviceInfo(ref srcName) != 0)
                        continue;

                    var whiteLevel = new DISPLAYCONFIG_SDR_WHITE_LEVEL
                    {
                        header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SDR_WHITE_LEVEL>(),
                            adapterId = paths[i].targetInfo.adapterId,
                            id = paths[i].targetInfo.id
                        }
                    };
                    if (DisplayConfigGetDeviceInfo(ref whiteLevel) == 0 && whiteLevel.SDRWhiteLevel > 0)
                    {
                        // Windows encodes SDRWhiteLevel as (nits / 80.0) * 1000
                        double nits = (whiteLevel.SDRWhiteLevel / 1000.0) * 80.0;
                        if (!string.IsNullOrEmpty(srcName.viewGdiDeviceName))
                            map[srcName.viewGdiDeviceName] = nits;
                    }
                }
            }
            catch
            {
            }
            return map;
        }

        #region DXGI & DisplayConfig Interop

        private const int DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 = 12;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(
            uint flags,
            ref uint numPathArrayElements,
            [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements,
            [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
            IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL requestPacket);

        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, IntPtr pData);
            [PreserveSig] int SetPrivateDataInterface(ref Guid Name, IntPtr pUnknown);
            [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, IntPtr pData);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
            [PreserveSig] int EnumAdapters(uint Adapter, out IntPtr ppAdapter);
            [PreserveSig] int MakeWindowAssociation(IntPtr WindowHandle, uint Flags);
            [PreserveSig] int GetWindowAssociation(out IntPtr pWindowHandle);
            [PreserveSig] int CreateSwapChain(IntPtr pDevice, IntPtr pDesc, out IntPtr ppSwapChain);
            [PreserveSig] int CreateSoftwareAdapter(IntPtr Module, out IntPtr ppAdapter);
            [PreserveSig] int EnumAdapters1(uint Adapter, out IntPtr ppAdapter);
            [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, IntPtr pData);
            [PreserveSig] int SetPrivateDataInterface(ref Guid Name, IntPtr pUnknown);
            [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, IntPtr pData);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
            [PreserveSig] int EnumOutputs(uint Output, out IntPtr ppOutput);
        }

        [ComImport, Guid("068346e8-aaec-4b84-add7-137f513f77a1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIOutput6
        {
            [PreserveSig] int SetPrivateData(ref Guid Name, uint DataSize, IntPtr pData);
            [PreserveSig] int SetPrivateDataInterface(ref Guid Name, IntPtr pUnknown);
            [PreserveSig] int GetPrivateData(ref Guid Name, ref uint pDataSize, IntPtr pData);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr ppParent);
            [PreserveSig] int GetDesc(IntPtr pDesc);
            [PreserveSig] int GetDisplayModeList(int EnumFormat, uint Flags, ref uint pNumModes, IntPtr pDesc);
            [PreserveSig] int FindClosestMatchingMode(IntPtr pModeToMatch, IntPtr pClosestMatch, IntPtr pConcernedDevice);
            [PreserveSig] int WaitForVBlank();
            [PreserveSig] int TakeOwnership(IntPtr pDevice, [MarshalAs(UnmanagedType.Bool)] bool Exclusive);
            [PreserveSig] void ReleaseOwnership();
            [PreserveSig] int GetGammaControlCapabilities(IntPtr pGammaCaps);
            [PreserveSig] int SetGammaControl(IntPtr pArray);
            [PreserveSig] int GetGammaControl(IntPtr pArray);
            [PreserveSig] int SetDisplaySurface(IntPtr pScanoutSurface);
            [PreserveSig] int GetDisplaySurfaceData(IntPtr pDestination);
            [PreserveSig] int GetFrameStatistics(IntPtr pStats);
            [PreserveSig] int GetDisplayModeList1(int EnumFormat, uint Flags, ref uint pNumModes, IntPtr pDesc);
            [PreserveSig] int FindClosestMatchingMode1(IntPtr pModeToMatch, IntPtr pClosestMatch, IntPtr pConcernedDevice);
            [PreserveSig] int WaitForVBlank1();
            [PreserveSig] int DuplicateOutput(IntPtr pDevice, out IntPtr ppOutputDuplication);
            [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool SupportsOverlays();
            [PreserveSig] int CheckOverlaySupport(int EnumFormat, IntPtr pConcernedDevice, out uint pFlags);
            [PreserveSig] int CheckOverlayColorSpaceSupport(int Format, int ColorSpace, IntPtr pConcernedDevice, out uint pFlags);
            [PreserveSig] int DuplicateOutput1(IntPtr pDevice, uint Flags, uint SupportedFormatsCount, IntPtr pSupportedFormats, out IntPtr ppOutputDuplication);
            [PreserveSig] int GetDesc1(out DXGI_OUTPUT_DESC1 pDesc);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_OUTPUT_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public RECT DesktopCoordinates;
            [MarshalAs(UnmanagedType.Bool)] public bool AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
            public uint BitsPerColor;
            public int ColorSpace;
            public float RedPrimaryX, RedPrimaryY;
            public float GreenPrimaryX, GreenPrimaryY;
            public float BluePrimaryX, BluePrimaryY;
            public float WhitePointX, WhitePointY;
            public float MinLuminance;
            public float MaxLuminance;
            public float MaxFullFrameLuminance;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public LUID adapterId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
            public byte[] data;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public int type;
            public uint size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint SDRWhiteLevel;
        }

        #endregion
    }
}
