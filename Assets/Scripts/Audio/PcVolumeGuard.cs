using UnityEngine;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Runtime.InteropServices;
#endif

namespace ByYourSight.Audio
{
    /// <summary>
    /// Holographic Remoting fix: the app runs on the laptop and its audio is captured AFTER the
    /// laptop's Windows volume, then streamed to the HoloLens. Final loudness on the headset is
    /// therefore (laptop master volume x app volume in Volume Mixer x HoloLens volume).
    /// A low laptop volume made the voice too quiet on the HoloLens.
    ///
    /// This guard (Windows Editor / Standalone only) periodically checks:
    ///  - this app's own session volume in the Windows Volume Mixer -> always raised to 100%,
    ///  - the laptop's master volume -> warned about, and optionally raised to a target level.
    /// It does nothing in the HoloLens UWP build (audio is local there).
    /// </summary>
    public class PcVolumeGuard : MonoBehaviour
    {
        [Tooltip("Force this app's Volume Mixer level to 100% and unmute it.")]
        public bool enforceAppSessionVolume = true;

        [Tooltip("Raise the laptop master volume when it is below the minimum (Remoting sends it to the HoloLens).")]
        public bool autoRaiseMasterVolume = true;

        [Tooltip("Below this master volume (0-1) a warning is logged / the volume is raised.")]
        [Range(0f, 1f)] public float minimumMasterVolume = 0.8f;

        [Tooltip("Master volume (0-1) to set when raising.")]
        [Range(0f, 1f)] public float targetMasterVolume = 1.0f;

        [Tooltip("How often (seconds) the volume is re-checked.")]
        [Range(1f, 30f)] public float checkIntervalSeconds = 3f;

        [Header("Status (read-only)")]
        [SerializeField] private float _masterVolume = -1f;
        [SerializeField] private bool _masterMuted;
        [SerializeField] private float _appSessionVolume = -1f;

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private float _nextCheck;
        private bool _comFailed;
        private bool _warnedLow;

        private void Start()
        {
            Check();
        }

        private void Update()
        {
            if (_comFailed || Time.unscaledTime < _nextCheck)
                return;
            Check();
        }

        private void Check()
        {
            _nextCheck = Time.unscaledTime + checkIntervalSeconds;
            object enumeratorObj = null;
            try
            {
                enumeratorObj = new MMDeviceEnumeratorComObject();
                var enumerator = (IMMDeviceEnumerator)enumeratorObj;
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out IMMDevice device));
                Guid ctx = Guid.Empty;

                // 1. Master (endpoint) volume of the laptop
                Guid iidEndpoint = typeof(IAudioEndpointVolume).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidEndpoint, ClsCtxAll, IntPtr.Zero, out object endpointObj));
                var endpoint = (IAudioEndpointVolume)endpointObj;
                endpoint.GetMasterVolumeLevelScalar(out _masterVolume);
                endpoint.GetMute(out _masterMuted);

                if (_masterMuted || _masterVolume < minimumMasterVolume)
                {
                    if (autoRaiseMasterVolume)
                    {
                        if (_masterMuted) endpoint.SetMute(false, ref ctx);
                        endpoint.SetMasterVolumeLevelScalar(Mathf.Max(targetMasterVolume, minimumMasterVolume), ref ctx);
                        Debug.Log($"[PcVolumeGuard] Laptop volume was {(_masterMuted ? "MUTED" : Mathf.RoundToInt(_masterVolume * 100f) + "%")}, raised to {Mathf.RoundToInt(targetMasterVolume * 100f)}% (Remoting audio to HoloLens follows it).");
                        endpoint.GetMasterVolumeLevelScalar(out _masterVolume);
                        endpoint.GetMute(out _masterMuted);
                    }
                    else if (!_warnedLow)
                    {
                        _warnedLow = true;
                        Debug.LogWarning($"[PcVolumeGuard] Laptop volume is {(_masterMuted ? "MUTED" : Mathf.RoundToInt(_masterVolume * 100f) + "%")}. The HoloLens (Remoting) will sound quiet. Raise the laptop volume.");
                    }
                }
                else
                {
                    _warnedLow = false;
                }
                Marshal.ReleaseComObject(endpointObj);

                // 2. This app's own session in the Volume Mixer
                if (enforceAppSessionVolume)
                {
                    Guid iidSession = typeof(IAudioSessionManager).GUID;
                    if (device.Activate(ref iidSession, ClsCtxAll, IntPtr.Zero, out object sessionMgrObj) == 0)
                    {
                        var mgr = (IAudioSessionManager)sessionMgrObj;
                        Guid sessionGuid = Guid.Empty;
                        if (mgr.GetSimpleAudioVolume(ref sessionGuid, 0, out ISimpleAudioVolume simple) == 0 && simple != null)
                        {
                            simple.GetMasterVolume(out _appSessionVolume);
                            simple.GetMute(out bool appMuted);
                            if (appMuted || _appSessionVolume < 0.999f)
                            {
                                simple.SetMute(false, ref ctx);
                                simple.SetMasterVolume(1f, ref ctx);
                                Debug.Log($"[PcVolumeGuard] App volume in Volume Mixer was {(appMuted ? "MUTED" : Mathf.RoundToInt(_appSessionVolume * 100f) + "%")}, set to 100%.");
                                _appSessionVolume = 1f;
                            }
                            Marshal.ReleaseComObject(simple);
                        }
                        Marshal.ReleaseComObject(sessionMgrObj);
                    }
                }

                Marshal.ReleaseComObject(device);
            }
            catch (Exception e)
            {
                _comFailed = true;
                Debug.LogWarning("[PcVolumeGuard] Windows volume check unavailable: " + e.Message);
            }
            finally
            {
                if (enumeratorObj != null) Marshal.ReleaseComObject(enumeratorObj);
            }
        }

        // ---- Windows Core Audio COM interop ----------------------------------------------

        private const int ClsCtxAll = 23; // CLSCTX_ALL

        private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
        private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        [ComImport, Guid("BFA971F1-4D5E-40BB-935E-967039BFBEE4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager
        {
            [PreserveSig] int GetAudioSessionControl(ref Guid sessionGuid, int streamFlags, out IntPtr sessionControl);
            [PreserveSig] int GetSimpleAudioVolume(ref Guid sessionGuid, int streamFlags, out ISimpleAudioVolume audioVolume);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }
#endif
    }
}
