using System;
using System.Runtime.InteropServices;

namespace BrightnessControl.Display
{
    /// <summary>
    /// Switches the projection mode (the Win + P menu) and tells whether the computer has a lid
    /// </summary>
    static class ProjectionController
    {
        /// <summary>
        /// Returns true if the computer has a lid
        /// </summary>
        public static bool HasLid()
        {
            try
            {
                var capabilities = new byte[CAPABILITIES_BUFFER_SIZE];
                return GetPwrCapabilities(capabilities) && capabilities[LID_PRESENT_OFFSET] != 0;
            }
            catch { return false; }
        }


        /// <summary>
        /// Returns true if the "PC screen only" mode is active
        /// </summary>
        public static bool IsPcScreenOnly()
        {
            uint pathCount, modeCount;
            if (GetDisplayConfigBufferSizes(QDC_DATABASE_CURRENT, out pathCount, out modeCount) != 0)
                return false;

            // the content of the arrays is not used, only the topology is
            var paths = new byte[pathCount * PATH_INFO_SIZE];
            var modes = new byte[modeCount * MODE_INFO_SIZE];

            uint topology;
            return QueryDisplayConfig(QDC_DATABASE_CURRENT, ref pathCount, paths, ref modeCount, modes, out topology) == 0
                && topology == TOPOLOGY_INTERNAL;
        }


        /// <summary>
        /// Switches to the "PC screen only" mode. Returns false if Windows refused.
        /// </summary>
        public static bool SetPcScreenOnly()
        {
            return SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | TOPOLOGY_INTERNAL) == 0;
        }

        #region Interop

        private const uint QDC_DATABASE_CURRENT = 4;
        private const uint TOPOLOGY_INTERNAL = 1;
        private const uint SDC_APPLY = 0x80;

        // sizes of DISPLAYCONFIG_PATH_INFO and DISPLAYCONFIG_MODE_INFO
        private const int PATH_INFO_SIZE = 72;
        private const int MODE_INFO_SIZE = 64;

        // SYSTEM_POWER_CAPABILITIES (76 bytes) starts with PowerButtonPresent, SleepButtonPresent, LidPresent
        private const int CAPABILITIES_BUFFER_SIZE = 128;
        private const int LID_PRESENT_OFFSET = 2;

        [DllImport("powrprof.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool GetPwrCapabilities([Out] byte[] capabilities);

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] byte[] pathArray, ref uint numModeInfoArrayElements, [Out] byte[] modeInfoArray, out uint currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int SetDisplayConfig(uint numPathArrayElements, IntPtr pathArray, uint numModeInfoArrayElements, IntPtr modeInfoArray, uint flags);

        #endregion
    }
}
