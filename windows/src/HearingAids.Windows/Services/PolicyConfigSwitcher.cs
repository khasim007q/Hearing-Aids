using System.Runtime.InteropServices;
using HearingAids.Core.AudioRouting;
using NAudio.CoreAudioApi;

namespace HearingAids.Windows.Services;

/// <summary>
/// Windows 10/11 default playback endpoint switcher using the undocumented but standard
/// IPolicyConfig COM interface (CPolicyConfigClient).
/// </summary>
public sealed class PolicyConfigSwitcher : IDefaultAudioDeviceController
{
    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    [ComImport]
    [Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClientComObject { }

    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, bool bVisible);
    }

    public string? GetDefaultPlaybackDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return device?.ID;
        }
        catch
        {
            return null;
        }
    }

    public bool TrySetDefaultPlaybackDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        try
        {
            // Verify device exists and is active before issuing COM SetDefaultEndpoint.
            using (var enumerator = new MMDeviceEnumerator())
            {
                var activeDevices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                bool exists = false;
                foreach (var d in activeDevices)
                {
                    if (string.Equals(d.ID, deviceId, StringComparison.OrdinalIgnoreCase))
                        exists = true;
                    d.Dispose();
                }

                if (!exists)
                    return false;
            }

            var policyConfig = (IPolicyConfig)new PolicyConfigClientComObject();
            try
            {
                int hrConsole = policyConfig.SetDefaultEndpoint(deviceId, ERole.Console);
                int hrMultimedia = policyConfig.SetDefaultEndpoint(deviceId, ERole.Multimedia);
                return hrConsole == 0 && hrMultimedia == 0;
            }
            finally
            {
                Marshal.FinalReleaseComObject(policyConfig);
            }
        }
        catch
        {
            return false;
        }
    }
}
