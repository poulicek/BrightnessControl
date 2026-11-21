using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BrightnessControl.Display
{
    /// <summary>
    /// Switches the HDR ("advanced color") of the active displays through the display configuration API
    /// </summary>
    static class HdrController
    {
        /// <summary>
        /// Returns true if at least one active display supports HDR
        /// </summary>
        public static bool IsSupported()
        {
            foreach (var target in getTargets())
                if (getState(target).Supported)
                    return true;

            return false;
        }


        /// <summary>
        /// Returns true if HDR is on for at least one display
        /// </summary>
        public static bool IsEnabled()
        {
            foreach (var target in getTargets())
            {
                var state = getState(target);
                if (state.Supported && state.Enabled)
                    return true;
            }

            return false;
        }


        /// <summary>
        /// Switches the HDR on all displays supporting it. Returns false if any of them refused.
        /// </summary>
        public static bool SetEnabled(bool enabled)
        {
            var success = true;
            foreach (var target in getTargets())
            {
                if (!getState(target).Supported)
                    continue;

                var info = new SetAdvancedColorState
                {
                    Header = createHeader(DEVICE_INFO_SET_ADVANCED_COLOR_STATE, Marshal.SizeOf(typeof(SetAdvancedColorState)), target),
                    Value = enabled ? 1u : 0u
                };

                success &= DisplayConfigSetDeviceInfo(ref info) == 0;
            }

            return success;
        }

        #region Helpers

        private struct Target
        {
            public Luid AdapterId;
            public uint Id;
        }

        private struct State
        {
            public bool Supported;
            public bool Enabled;
        }


        /// <summary>
        /// Returns the monitors of the active display paths
        /// </summary>
        private static List<Target> getTargets()
        {
            var targets = new List<Target>();

            uint pathCount, modeCount;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out modeCount) != 0)
                return targets;

            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return targets;

            for (int i = 0; i < pathCount; i++)
                targets.Add(new Target { AdapterId = paths[i].TargetAdapterId, Id = paths[i].TargetId });

            return targets;
        }


        private static State getState(Target target)
        {
            var info = new GetAdvancedColorInfo
            {
                Header = createHeader(DEVICE_INFO_GET_ADVANCED_COLOR_INFO, Marshal.SizeOf(typeof(GetAdvancedColorInfo)), target)
            };

            if (DisplayConfigGetDeviceInfo(ref info) != 0)
                return new State();

            return new State { Supported = (info.Value & 0x1) != 0, Enabled = (info.Value & 0x2) != 0 };
        }


        private static DeviceInfoHeader createHeader(int type, int size, Target target)
        {
            return new DeviceInfoHeader { Type = type, Size = (uint)size, AdapterId = target.AdapterId, Id = target.Id };
        }

        #endregion

        #region Interop

        private const uint QDC_ONLY_ACTIVE_PATHS = 2;
        private const int DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
        private const int DEVICE_INFO_SET_ADVANCED_COLOR_STATE = 10;

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInfoHeader
        {
            public int Type;
            public uint Size;
            public Luid AdapterId;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GetAdvancedColorInfo
        {
            public DeviceInfoHeader Header;
            public uint Value;
            public int ColorEncoding;
            public uint BitsPerColorChannel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SetAdvancedColorState
        {
            public DeviceInfoHeader Header;
            public uint Value;
        }

        // DISPLAYCONFIG_PATH_INFO (72 bytes): source info (20), target info (48), flags (4)
        [StructLayout(LayoutKind.Sequential)]
        private struct PathInfo
        {
            public Luid SourceAdapterId;
            public uint SourceId;
            public uint SourceModeInfoIdx;
            public uint SourceStatusFlags;

            public Luid TargetAdapterId;
            public uint TargetId;
            public uint TargetModeInfoIdx;
            public int OutputTechnology;
            public int Rotation;
            public int Scaling;
            public uint RefreshRateNumerator;
            public uint RefreshRateDenominator;
            public int ScanLineOrdering;
            public int TargetAvailable;
            public uint TargetStatusFlags;

            public uint Flags;
        }

        // DISPLAYCONFIG_MODE_INFO (64 bytes), the content is not used
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct ModeInfo
        {
            public uint InfoType;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray, ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref GetAdvancedColorInfo requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigSetDeviceInfo(ref SetAdvancedColorState setPacket);

        #endregion
    }
}
