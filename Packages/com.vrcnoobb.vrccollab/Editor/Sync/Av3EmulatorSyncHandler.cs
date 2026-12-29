using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Live Play Mode synchronization for VRChat avatar emulators:
    /// - Lyuma Av3Emulator (Lyuma.Av3Emulator.Runtime.LyumaAv3Runtime)
    /// - BlackStartX Gesture Manager (BlackStartX.GestureManager.GestureManager / ModuleVrc3)
    ///
    /// Uses cached reflection so VRCCollab stays 100% dependency-free and compiles cleanly
    /// whether or not either emulator package is installed.
    /// </summary>
    public sealed class Av3EmulatorSyncHandler
    {
        private const double PollIntervalSec = 1.0 / 15.0; // 15 Hz live parameter polling in Play Mode
        private const float FloatEpsilon = 0.0005f;

        public sealed class PeerPlayInfo
        {
            public string PeerId;
            public string DisplayName;
            public bool InPlayMode;
            public string EmulatorType;
            public string AvatarKey;
            public double LastUpdateTime;
        }

        private sealed class AvatarParamSnapshot
        {
            public string AvatarKey = "";
            public string EmulatorType = "none";
            public readonly Dictionary<string, float> Floats = new Dictionary<string, float>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> Ints = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, bool> Bools = new Dictionary<string, bool>(StringComparer.Ordinal);
            public Av3BuiltinStateDto Builtins = new Av3BuiltinStateDto();
            public bool HasBaseline;
        }

        // Reflection caches (resolved lazily once per domain)
        private bool _reflectionResolved;

        // Lyuma Av3Emulator reflection
        private Type _lyumaRuntimeType;
        private FieldInfo _lyumaFloatsField;
        private FieldInfo _lyumaIntsField;
        private FieldInfo _lyumaBoolsField;
        private FieldInfo _lyumaIsMirrorField;
        private FieldInfo _lyumaIsShadowField;
        private FieldInfo _lyumaSyncSourceField;
        private FieldInfo _lyumaSourcePathField;
        private FieldInfo _lyumaAvadescField;
        private FieldInfo _lyumaResetAvatarField;
        // Builtins
        private FieldInfo _lyumaVisemeField;
        private FieldInfo _lyumaVisemeIdxField;
        private FieldInfo _lyumaVoiceField;
        private FieldInfo _lyumaGestureLeftField;
        private FieldInfo _lyumaGestureLeftIdxField;
        private FieldInfo _lyumaGestureLeftWeightField;
        private FieldInfo _lyumaGestureRightField;
        private FieldInfo _lyumaGestureRightIdxField;
        private FieldInfo _lyumaGestureRightWeightField;
        private FieldInfo _lyumaVelocityField;
        private FieldInfo _lyumaAngularYField;
        private FieldInfo _lyumaUprightField;
        private FieldInfo _lyumaGroundedField;
        private FieldInfo _lyumaSeatedField;
        private FieldInfo _lyumaAfkField;
        private FieldInfo _lyumaTrackingTypeField;
        private FieldInfo _lyumaTrackingTypeIdxField;
        private FieldInfo _lyumaVrModeField;
        private FieldInfo _lyumaMuteSelfField;
        private FieldInfo _lyumaEarmuffsField;
        private FieldInfo _lyumaInStationField;
        private FieldInfo _lyumaAvatarHeightField;

        // Lyuma param item reflection
        private FieldInfo _lyumaFloatName;
        private PropertyInfo _lyumaFloatExportedProp;
        private FieldInfo _lyumaFloatValue;
        private FieldInfo _lyumaFloatExprValue;
        private FieldInfo _lyumaFloatLastExprValue;
        private FieldInfo _lyumaIntName;
        private FieldInfo _lyumaIntValue;
        private FieldInfo _lyumaBoolName;
        private FieldInfo _lyumaBoolValue;

        // Gesture Manager reflection
        private Type _gmType;
        private FieldInfo _gmModuleField;
        private Type _gmModuleVrc3Type;
        private FieldInfo _gmModuleParamsField;
        private FieldInfo _gmModuleAvatarField;
        private MethodInfo _gmModuleResetMethod;
        private FieldInfo _gmParamNameField;
        private FieldInfo _gmParamTypeField;
        private MethodInfo _gmParamFloatGetter;
        private MethodInfo _gmParamIntGetter;
        private MethodInfo _gmParamBoolGetter;
        private MethodInfo _gmParamSetFloat;
        private MethodInfo _gmParamSetInt;
        private MethodInfo _gmParamSetBool;

        private readonly Action<Av3SyncPayload, string> _sendAv3;
        private readonly Func<string> _getPeerId;
        private readonly Func<bool> _canEdit;
        private readonly Action<string> _log;
        private readonly Action _onStateChanged;

        private readonly Dictionary<string, AvatarParamSnapshot> _localSnapshots = new Dictionary<string, AvatarParamSnapshot>(StringComparer.Ordinal);
        private readonly Dictionary<string, PeerPlayInfo> _peerPlayStates = new Dictionary<string, PeerPlayInfo>(StringComparer.Ordinal);
        private readonly Dictionary<string, Av3SyncPayload> _pendingRemoteFullStates = new Dictionary<string, Av3SyncPayload>(StringComparer.Ordinal);

        private double _lastPollTime;
        private bool _sentRequestAfterPlayEnter;
        private bool _announcedPlayMode;
        private double _playEnteredTime;
        private string _detectedEmulatorName = "None";
        private int _trackedAvatarCount;

        public IReadOnlyDictionary<string, PeerPlayInfo> PeerPlayStates => _peerPlayStates;
        public string DetectedEmulatorName => _detectedEmulatorName;
        public int TrackedAvatarCount => _trackedAvatarCount;
        public bool IsAnyPeerInPlayMode
        {
            get
            {
                foreach (var kv in _peerPlayStates)
                    if (kv.Value != null && kv.Value.InPlayMode)
                        return true;
                return false;
            }
        }

        public Av3EmulatorSyncHandler(
            Action<Av3SyncPayload, string> sendAv3,
            Func<string> getPeerId,
            Func<bool> canEdit,
            Action<string> log,
            Action onStateChanged)
        {
            _sendAv3 = sendAv3;
            _getPeerId = getPeerId;
            _canEdit = canEdit;
            _log = log;
            _onStateChanged = onStateChanged;
        }

        public void Clear()
        {
            _localSnapshots.Clear();
            _peerPlayStates.Clear();
            _pendingRemoteFullStates.Clear();
            _sentRequestAfterPlayEnter = false;
            _announcedPlayMode = false;
            _trackedAvatarCount = 0;
            _detectedEmulatorName = "None";
        }

        public void RemovePeer(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return;
            if (_peerPlayStates.Remove(peerId))
                _onStateChanged?.Invoke();
        }

        public void OnConnectedOrResumed()
        {
            EnsureReflection();
            if (!CollabSettings.SyncAv3Emulator) return;

            bool playing = EditorApplication.isPlaying;
            _announcedPlayMode = playing;
            _sentRequestAfterPlayEnter = false;
            _playEnteredTime = EditorApplication.timeSinceStartup;

            BroadcastPlayStatus(playing);

            if (playing)
            {
                _localSnapshots.Clear();
                SendStateRequest();
            }
        }

        public void OnPeerJoined(string peerId)
        {
            if (!CollabSettings.SyncAv3Emulator) return;
            if (EditorApplication.isPlaying)
            {
                BroadcastPlayStatus(true, targetPeerId: peerId);
            }
        }

        public void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            EnsureReflection();

            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                _localSnapshots.Clear();
                _pendingRemoteFullStates.Clear();
                _sentRequestAfterPlayEnter = false;
                _announcedPlayMode = true;
                _playEnteredTime = EditorApplication.timeSinceStartup;

                if (CollabSettings.SyncAv3Emulator)
                {
                    BroadcastPlayStatus(true);
                    SendStateRequest();
                }
                _onStateChanged?.Invoke();
            }
            else if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
            {
                _localSnapshots.Clear();
                _pendingRemoteFullStates.Clear();
                _trackedAvatarCount = 0;
                _detectedEmulatorName = "None";

                if (CollabSettings.SyncAv3Emulator && (_announcedPlayMode || state == PlayModeStateChange.EnteredEditMode))
                {
                    _announcedPlayMode = false;
                    BroadcastPlayStatus(false);
                }
                _onStateChanged?.Invoke();
            }
        }

        public void Tick(double now)
        {
            if (!CollabSettings.SyncAv3Emulator) return;
            if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode) return;

            if (now - _lastPollTime < PollIntervalSec) return;
            _lastPollTime = now;

            EnsureReflection();

            // Discover active local emulators
            var lyumaRuntimes = FindLocalLyumaRuntimes();
            var gmModules = FindActiveGestureManagerModules();

            int totalCount = lyumaRuntimes.Count + gmModules.Count;
            string prevEmu = _detectedEmulatorName;
            int prevCount = _trackedAvatarCount;

            if (lyumaRuntimes.Count > 0 && gmModules.Count > 0)
                _detectedEmulatorName = "Lyuma AV3 + Gesture Manager";
            else if (lyumaRuntimes.Count > 0)
                _detectedEmulatorName = "Lyuma AV3 Emulator";
            else if (gmModules.Count > 0)
                _detectedEmulatorName = "Gesture Manager";
            else
                _detectedEmulatorName = "None detected in Play Mode";

            _trackedAvatarCount = totalCount;
            if (prevEmu != _detectedEmulatorName || prevCount != _trackedAvatarCount)
            {
                if (totalCount > 0)
                    BroadcastPlayStatus(true);
                _onStateChanged?.Invoke();
            }

            // Apply any remote full states that arrived before local emulators finished initializing
            if (totalCount > 0 && _pendingRemoteFullStates.Count > 0)
            {
                var pendingCopy = new List<Av3SyncPayload>(_pendingRemoteFullStates.Values);
                _pendingRemoteFullStates.Clear();
                for (int i = 0; i < pendingCopy.Count; i++)
                {
                    ApplyRemoteStateToEmulators(pendingCopy[i], lyumaRuntimes, gmModules);
                }
            }

            // Request state once runtimes are ready (if another peer is already playing)
            if (totalCount > 0 && !_sentRequestAfterPlayEnter && (now - _playEnteredTime) >= 0.35)
            {
                _sentRequestAfterPlayEnter = true;
                if (IsAnyPeerInPlayMode)
                    SendStateRequest();
            }

            // Poll local runtimes & broadcast deltas (Editors/Host only)
            bool canEdit = _canEdit == null || _canEdit();
            for (int i = 0; i < lyumaRuntimes.Count; i++)
            {
                PollLyumaRuntime(lyumaRuntimes[i], canEdit);
            }
            for (int i = 0; i < gmModules.Count; i++)
            {
                PollGestureManagerModule(gmModules[i], canEdit);
            }
        }

        public void PushFullStateNow(string targetPeerId = "")
        {
            if (!CollabSettings.SyncAv3Emulator || !EditorApplication.isPlaying) return;
            if (_canEdit != null && !_canEdit()) return;
            EnsureReflection();

            var lyumaRuntimes = FindLocalLyumaRuntimes();
            for (int i = 0; i < lyumaRuntimes.Count; i++)
            {
                var payload = CaptureFullLyumaPayload(lyumaRuntimes[i], out string key);
                if (payload != null)
                {
                    UpdateSnapshotFromPayload(key, "lyuma", payload);
                    _sendAv3?.Invoke(payload, targetPeerId ?? "");
                }
            }

            var gmModules = FindActiveGestureManagerModules();
            for (int i = 0; i < gmModules.Count; i++)
            {
                var payload = CaptureFullGmPayload(gmModules[i], out string key);
                if (payload != null)
                {
                    UpdateSnapshotFromPayload(key, "gesture_manager", payload);
                    _sendAv3?.Invoke(payload, targetPeerId ?? "");
                }
            }
        }

        public void ResetAllAvatarsAndBroadcast()
        {
            if (!EditorApplication.isPlaying) return;
            if (_canEdit != null && !_canEdit()) return;
            EnsureReflection();

            ResetLocalEmulators("");

            if (CollabSettings.SyncAv3Emulator)
            {
                _sendAv3?.Invoke(new Av3SyncPayload
                {
                    peerId = _getPeerId?.Invoke() ?? "",
                    displayName = CollabSettings.DisplayName,
                    action = "reset",
                    emulatorType = GetPrimaryEmulatorTag(),
                    inPlayMode = true
                }, "");
            }
        }

        public void ApplyRemoteAv3Sync(Av3SyncPayload payload, string senderId)
        {
            if (payload == null) return;
            string pid = !string.IsNullOrEmpty(senderId) ? senderId : payload.peerId;

            switch (payload.action)
            {
                case "play_status":
                    HandleRemotePlayStatus(pid, payload);
                    break;

                case "request_state":
                    if (CollabSettings.SyncAv3Emulator && EditorApplication.isPlaying && (_canEdit == null || _canEdit()))
                    {
                        PushFullStateNow(pid);
                    }
                    break;

                case "state":
                    HandleRemoteState(pid, payload);
                    break;

                case "reset":
                    if (CollabSettings.SyncAv3Emulator && EditorApplication.isPlaying)
                    {
                        EnsureReflection();
                        ResetLocalEmulators(payload.avatarKey);
                        _log?.Invoke($"[AV3] {payload.displayName} reset avatar emulator state.");
                    }
                    break;
            }
        }

        private void HandleRemotePlayStatus(string pid, Av3SyncPayload payload)
        {
            if (string.IsNullOrEmpty(pid)) return;
            bool wasPlaying = _peerPlayStates.TryGetValue(pid, out var existing) && existing.InPlayMode;

            _peerPlayStates[pid] = new PeerPlayInfo
            {
                PeerId = pid,
                DisplayName = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName,
                InPlayMode = payload.inPlayMode,
                EmulatorType = payload.emulatorType ?? "",
                AvatarKey = payload.avatarKey ?? "",
                LastUpdateTime = EditorApplication.timeSinceStartup
            };

            if (payload.inPlayMode && !wasPlaying)
            {
                _log?.Invoke($"[AV3] {payload.displayName} entered Play Mode ({(string.IsNullOrEmpty(payload.emulatorType) ? "AV3" : payload.emulatorType)}).");
                if (CollabSettings.SyncAv3Emulator && CollabSettings.AutoFollowPlayMode && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    _log?.Invoke("[AV3] Auto-following peer into Play Mode...");
                    EditorApplication.delayCall += () =>
                    {
                        if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                            EditorApplication.isPlaying = true;
                    };
                }
            }
            else if (!payload.inPlayMode && wasPlaying)
            {
                _log?.Invoke($"[AV3] {payload.displayName} exited Play Mode.");
                if (CollabSettings.SyncAv3Emulator && CollabSettings.AutoFollowPlayMode && EditorApplication.isPlaying && !IsAnyPeerInPlayMode)
                {
                    _log?.Invoke("[AV3] All peers exited Play Mode — auto-exiting Play Mode...");
                    EditorApplication.delayCall += () =>
                    {
                        if (EditorApplication.isPlaying)
                            EditorApplication.isPlaying = false;
                    };
                }
            }

            _onStateChanged?.Invoke();
        }

        private void HandleRemoteState(string pid, Av3SyncPayload payload)
        {
            if (!CollabSettings.SyncAv3Emulator) return;

            if (!string.IsNullOrEmpty(pid))
            {
                if (!_peerPlayStates.TryGetValue(pid, out var info))
                {
                    info = new PeerPlayInfo { PeerId = pid };
                    _peerPlayStates[pid] = info;
                }
                info.DisplayName = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName;
                info.InPlayMode = true;
                info.EmulatorType = payload.emulatorType ?? info.EmulatorType;
                info.AvatarKey = payload.avatarKey ?? info.AvatarKey;
                info.LastUpdateTime = EditorApplication.timeSinceStartup;
            }

            if (!EditorApplication.isPlaying) return;

            EnsureReflection();
            var lyumaRuntimes = FindLocalLyumaRuntimes();
            var gmModules = FindActiveGestureManagerModules();

            if (lyumaRuntimes.Count == 0 && gmModules.Count == 0)
            {
                // Queue latest state until local runtime finishes initializing in Play Mode
                string queueKey = string.IsNullOrEmpty(payload.avatarKey) ? "__default__" : payload.avatarKey;
                _pendingRemoteFullStates[queueKey] = payload;
                return;
            }

            ApplyRemoteStateToEmulators(payload, lyumaRuntimes, gmModules);
        }

        private void BroadcastPlayStatus(bool playing, string targetPeerId = "")
        {
            string emuTag = playing ? GetPrimaryEmulatorTag() : "";
            _sendAv3?.Invoke(new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "play_status",
                emulatorType = emuTag,
                inPlayMode = playing
            }, targetPeerId ?? "");
        }

        private void SendStateRequest()
        {
            _sendAv3?.Invoke(new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "request_state",
                emulatorType = GetPrimaryEmulatorTag(),
                inPlayMode = true
            }, "");
        }

        private string GetPrimaryEmulatorTag()
        {
            if (_detectedEmulatorName.Contains("Lyuma")) return "lyuma";
            if (_detectedEmulatorName.Contains("Gesture")) return "gesture_manager";
            return "";
        }

        // ---- Lyuma Av3Emulator Integration ----

        private List<Component> FindLocalLyumaRuntimes()
        {
            var result = new List<Component>();
            if (_lyumaRuntimeType == null) return result;

            var found = UnityEngine.Object.FindObjectsOfType(_lyumaRuntimeType, false);
            if (found == null) return result;

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < found.Length; i++)
            {
                var comp = found[i] as Component;
                if (comp == null || !comp.gameObject.activeInHierarchy) continue;
                if (comp is Behaviour beh && !beh.isActiveAndEnabled) continue;

                bool isMirror = _lyumaIsMirrorField != null && (bool)_lyumaIsMirrorField.GetValue(comp);
                bool isShadow = _lyumaIsShadowField != null && (bool)_lyumaIsShadowField.GetValue(comp);
                if (isMirror || isShadow) continue;

                if (_lyumaSyncSourceField != null)
                {
                    var syncSource = _lyumaSyncSourceField.GetValue(comp);
                    if (syncSource != null && !ReferenceEquals(syncSource, comp))
                        continue; // Skip non-local clones (Lyuma syncs them automatically from local runtime)
                }

                string key = GetLyumaAvatarKey(comp);
                if (!string.IsNullOrEmpty(key) && !seenKeys.Add(key))
                    continue; // Guard against duplicate enabled runtimes with the same key

                result.Add(comp);
            }
            return result;
        }

        private string GetLyumaAvatarKey(Component rt)
        {
            if (rt == null) return "";
            if (_lyumaAvadescField != null)
            {
                var desc = _lyumaAvadescField.GetValue(rt) as Component;
                if (desc != null)
                    return NormalizeAvatarKey(desc.gameObject.name);
            }
            if (_lyumaSourcePathField != null)
            {
                string sp = _lyumaSourcePathField.GetValue(rt) as string;
                if (!string.IsNullOrEmpty(sp))
                    return NormalizeAvatarKey(sp);
            }
            return NormalizeAvatarKey(rt.gameObject.name);
        }

        private void PollLyumaRuntime(Component rt, bool canEdit)
        {
            string key = GetLyumaAvatarKey(rt);
            if (string.IsNullOrEmpty(key)) return;

            if (!_localSnapshots.TryGetValue(key, out var snap))
            {
                snap = new AvatarParamSnapshot { AvatarKey = key, EmulatorType = "lyuma" };
                _localSnapshots[key] = snap;
            }

            var deltaFloats = new List<Av3FloatParamDto>();
            var deltaInts = new List<Av3IntParamDto>();
            var deltaBools = new List<Av3BoolParamDto>();
            bool builtinsChanged = false;

            // Floats
            if (_lyumaFloatsField != null && _lyumaFloatsField.GetValue(rt) is IList floatsList)
            {
                for (int i = 0; i < floatsList.Count; i++)
                {
                    var item = floatsList[i];
                    if (item == null) continue;
                    string name = _lyumaFloatName?.GetValue(item) as string;
                    if (string.IsNullOrEmpty(name)) continue;

                    float val = ProtoMath.Safe(ReadLyumaFloat(item));
                    if (!snap.HasBaseline || !snap.Floats.TryGetValue(name, out float prev) || Mathf.Abs(val - prev) > FloatEpsilon)
                    {
                        snap.Floats[name] = val;
                        if (snap.HasBaseline)
                            deltaFloats.Add(new Av3FloatParamDto { name = name, value = val });
                    }
                }
            }

            // Ints
            if (_lyumaIntsField != null && _lyumaIntsField.GetValue(rt) is IList intsList)
            {
                for (int i = 0; i < intsList.Count; i++)
                {
                    var item = intsList[i];
                    if (item == null) continue;
                    string name = _lyumaIntName?.GetValue(item) as string;
                    if (string.IsNullOrEmpty(name)) continue;

                    int val = _lyumaIntValue != null ? (int)_lyumaIntValue.GetValue(item) : 0;
                    if (!snap.HasBaseline || !snap.Ints.TryGetValue(name, out int prev) || val != prev)
                    {
                        snap.Ints[name] = val;
                        if (snap.HasBaseline)
                            deltaInts.Add(new Av3IntParamDto { name = name, value = val });
                    }
                }
            }

            // Bools
            if (_lyumaBoolsField != null && _lyumaBoolsField.GetValue(rt) is IList boolsList)
            {
                for (int i = 0; i < boolsList.Count; i++)
                {
                    var item = boolsList[i];
                    if (item == null) continue;
                    string name = _lyumaBoolName?.GetValue(item) as string;
                    if (string.IsNullOrEmpty(name)) continue;

                    bool val = _lyumaBoolValue != null && (bool)_lyumaBoolValue.GetValue(item);
                    if (!snap.HasBaseline || !snap.Bools.TryGetValue(name, out bool prev) || val != prev)
                    {
                        snap.Bools[name] = val;
                        if (snap.HasBaseline)
                            deltaBools.Add(new Av3BoolParamDto { name = name, value = val });
                    }
                }
            }

            // Builtins
            var curBuiltins = ReadLyumaBuiltins(rt);
            if (!snap.HasBaseline)
            {
                snap.Builtins = curBuiltins;
                snap.HasBaseline = true;
                return;
            }

            if (!BuiltinsEqual(snap.Builtins, curBuiltins))
            {
                snap.Builtins = curBuiltins;
                builtinsChanged = true;
            }

            if (!canEdit) return;
            if (deltaFloats.Count == 0 && deltaInts.Count == 0 && deltaBools.Count == 0 && !builtinsChanged)
                return;

            var payload = new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "state",
                emulatorType = "lyuma",
                avatarKey = key,
                inPlayMode = true,
                fullSync = false,
                floats = deltaFloats,
                ints = deltaInts,
                bools = deltaBools,
                builtins = builtinsChanged ? curBuiltins : new Av3BuiltinStateDto { hasBuiltins = false }
            };
            _sendAv3?.Invoke(payload, "");
        }

        private Av3SyncPayload CaptureFullLyumaPayload(Component rt, out string key)
        {
            key = GetLyumaAvatarKey(rt);
            if (string.IsNullOrEmpty(key)) return null;

            var payload = new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "state",
                emulatorType = "lyuma",
                avatarKey = key,
                inPlayMode = true,
                fullSync = true,
                builtins = ReadLyumaBuiltins(rt)
            };

            if (_lyumaFloatsField != null && _lyumaFloatsField.GetValue(rt) is IList floatsList)
            {
                for (int i = 0; i < floatsList.Count; i++)
                {
                    var item = floatsList[i];
                    if (item == null) continue;
                    string name = _lyumaFloatName?.GetValue(item) as string;
                    if (!string.IsNullOrEmpty(name))
                        payload.floats.Add(new Av3FloatParamDto { name = name, value = ProtoMath.Safe(ReadLyumaFloat(item)) });
                }
            }

            if (_lyumaIntsField != null && _lyumaIntsField.GetValue(rt) is IList intsList)
            {
                for (int i = 0; i < intsList.Count; i++)
                {
                    var item = intsList[i];
                    if (item == null) continue;
                    string name = _lyumaIntName?.GetValue(item) as string;
                    if (!string.IsNullOrEmpty(name))
                        payload.ints.Add(new Av3IntParamDto { name = name, value = _lyumaIntValue != null ? (int)_lyumaIntValue.GetValue(item) : 0 });
                }
            }

            if (_lyumaBoolsField != null && _lyumaBoolsField.GetValue(rt) is IList boolsList)
            {
                for (int i = 0; i < boolsList.Count; i++)
                {
                    var item = boolsList[i];
                    if (item == null) continue;
                    string name = _lyumaBoolName?.GetValue(item) as string;
                    if (!string.IsNullOrEmpty(name))
                        payload.bools.Add(new Av3BoolParamDto { name = name, value = _lyumaBoolValue != null && (bool)_lyumaBoolValue.GetValue(item) });
                }
            }

            return payload;
        }

        private float ReadLyumaFloat(object item)
        {
            if (_lyumaFloatExportedProp != null)
            {
                try { return (float)_lyumaFloatExportedProp.GetValue(item); } catch { }
            }
            if (_lyumaFloatValue != null)
                return (float)_lyumaFloatValue.GetValue(item);
            return 0f;
        }

        private void WriteLyumaFloat(object item, float val)
        {
            val = ProtoMath.Safe(val);
            if (_lyumaFloatExportedProp != null && _lyumaFloatExportedProp.CanWrite)
            {
                try
                {
                    _lyumaFloatExportedProp.SetValue(item, val);
                    return;
                }
                catch { }
            }
            _lyumaFloatValue?.SetValue(item, val);
            _lyumaFloatExprValue?.SetValue(item, val);
            _lyumaFloatLastExprValue?.SetValue(item, val);
        }

        private Av3BuiltinStateDto ReadLyumaBuiltins(Component rt)
        {
            var dto = new Av3BuiltinStateDto { hasBuiltins = true };
            if (_lyumaVisemeIdxField != null) dto.visemeIdx = (int)_lyumaVisemeIdxField.GetValue(rt);
            if (_lyumaVoiceField != null) dto.voice = ProtoMath.Safe((float)_lyumaVoiceField.GetValue(rt));
            if (_lyumaGestureLeftIdxField != null) dto.gestureLeftIdx = (int)_lyumaGestureLeftIdxField.GetValue(rt);
            if (_lyumaGestureLeftWeightField != null) dto.gestureLeftWeight = ProtoMath.Safe((float)_lyumaGestureLeftWeightField.GetValue(rt));
            if (_lyumaGestureRightIdxField != null) dto.gestureRightIdx = (int)_lyumaGestureRightIdxField.GetValue(rt);
            if (_lyumaGestureRightWeightField != null) dto.gestureRightWeight = ProtoMath.Safe((float)_lyumaGestureRightWeightField.GetValue(rt));
            if (_lyumaVelocityField != null) dto.velocity = ProtoMath.ToArray((Vector3)_lyumaVelocityField.GetValue(rt));
            if (_lyumaAngularYField != null) dto.angularY = ProtoMath.Safe((float)_lyumaAngularYField.GetValue(rt));
            if (_lyumaUprightField != null) dto.upright = ProtoMath.Safe((float)_lyumaUprightField.GetValue(rt));
            if (_lyumaGroundedField != null) dto.grounded = (bool)_lyumaGroundedField.GetValue(rt);
            if (_lyumaSeatedField != null) dto.seated = (bool)_lyumaSeatedField.GetValue(rt);
            if (_lyumaAfkField != null) dto.afk = (bool)_lyumaAfkField.GetValue(rt);
            if (_lyumaTrackingTypeIdxField != null) dto.trackingTypeIdx = (int)_lyumaTrackingTypeIdxField.GetValue(rt);
            if (_lyumaVrModeField != null) dto.vrMode = (bool)_lyumaVrModeField.GetValue(rt);
            if (_lyumaMuteSelfField != null) dto.muteSelf = (bool)_lyumaMuteSelfField.GetValue(rt);
            if (_lyumaEarmuffsField != null) dto.earmuffs = (bool)_lyumaEarmuffsField.GetValue(rt);
            if (_lyumaInStationField != null) dto.inStation = (bool)_lyumaInStationField.GetValue(rt);
            if (_lyumaAvatarHeightField != null) dto.avatarHeight = ProtoMath.Safe((float)_lyumaAvatarHeightField.GetValue(rt));
            return dto;
        }

        private void ApplyLyumaBuiltins(Component rt, Av3BuiltinStateDto dto)
        {
            if (dto == null || !dto.hasBuiltins) return;

            if (_lyumaVisemeIdxField != null) _lyumaVisemeIdxField.SetValue(rt, dto.visemeIdx);
            if (_lyumaVisemeField != null) SetEnumSafe(_lyumaVisemeField, rt, dto.visemeIdx);
            if (_lyumaVoiceField != null) _lyumaVoiceField.SetValue(rt, ProtoMath.Safe(dto.voice));

            if (_lyumaGestureLeftIdxField != null) _lyumaGestureLeftIdxField.SetValue(rt, dto.gestureLeftIdx);
            if (_lyumaGestureLeftField != null) SetEnumSafe(_lyumaGestureLeftField, rt, dto.gestureLeftIdx);
            if (_lyumaGestureLeftWeightField != null) _lyumaGestureLeftWeightField.SetValue(rt, ProtoMath.Safe(dto.gestureLeftWeight));

            if (_lyumaGestureRightIdxField != null) _lyumaGestureRightIdxField.SetValue(rt, dto.gestureRightIdx);
            if (_lyumaGestureRightField != null) SetEnumSafe(_lyumaGestureRightField, rt, dto.gestureRightIdx);
            if (_lyumaGestureRightWeightField != null) _lyumaGestureRightWeightField.SetValue(rt, ProtoMath.Safe(dto.gestureRightWeight));

            if (_lyumaVelocityField != null && dto.velocity != null && dto.velocity.Length >= 3)
                _lyumaVelocityField.SetValue(rt, ProtoMath.ToVector3(dto.velocity));
            if (_lyumaAngularYField != null) _lyumaAngularYField.SetValue(rt, ProtoMath.Safe(dto.angularY));
            if (_lyumaUprightField != null) _lyumaUprightField.SetValue(rt, ProtoMath.Safe(dto.upright));
            if (_lyumaGroundedField != null) _lyumaGroundedField.SetValue(rt, dto.grounded);
            if (_lyumaSeatedField != null) _lyumaSeatedField.SetValue(rt, dto.seated);
            if (_lyumaAfkField != null) _lyumaAfkField.SetValue(rt, dto.afk);

            if (_lyumaTrackingTypeIdxField != null) _lyumaTrackingTypeIdxField.SetValue(rt, dto.trackingTypeIdx);
            if (_lyumaTrackingTypeField != null) SetEnumSafe(_lyumaTrackingTypeField, rt, dto.trackingTypeIdx);

            if (_lyumaVrModeField != null) _lyumaVrModeField.SetValue(rt, dto.vrMode);
            if (_lyumaMuteSelfField != null) _lyumaMuteSelfField.SetValue(rt, dto.muteSelf);
            if (_lyumaEarmuffsField != null) _lyumaEarmuffsField.SetValue(rt, dto.earmuffs);
            if (_lyumaInStationField != null) _lyumaInStationField.SetValue(rt, dto.inStation);
            if (_lyumaAvatarHeightField != null && dto.avatarHeight > 0.01f)
                _lyumaAvatarHeightField.SetValue(rt, ProtoMath.Safe(dto.avatarHeight));
        }

        private void ApplyRemoteToLyuma(Component rt, Av3SyncPayload payload)
        {
            string key = GetLyumaAvatarKey(rt);
            if (!_localSnapshots.TryGetValue(key, out var snap))
            {
                snap = new AvatarParamSnapshot { AvatarKey = key, EmulatorType = "lyuma" };
                _localSnapshots[key] = snap;
            }

            if (payload.floats != null && payload.floats.Count > 0 && _lyumaFloatsField?.GetValue(rt) is IList floatsList)
            {
                var map = new Dictionary<string, object>(floatsList.Count, StringComparer.Ordinal);
                for (int i = 0; i < floatsList.Count; i++)
                {
                    var item = floatsList[i];
                    string n = item != null ? _lyumaFloatName?.GetValue(item) as string : null;
                    if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n)) map[n] = item;
                }
                for (int i = 0; i < payload.floats.Count; i++)
                {
                    var f = payload.floats[i];
                    if (map.TryGetValue(f.name, out var item))
                    {
                        float safeVal = ProtoMath.Safe(f.value);
                        WriteLyumaFloat(item, safeVal);
                        snap.Floats[f.name] = safeVal;
                    }
                }
            }

            if (payload.ints != null && payload.ints.Count > 0 && _lyumaIntsField?.GetValue(rt) is IList intsList)
            {
                var map = new Dictionary<string, object>(intsList.Count, StringComparer.Ordinal);
                for (int i = 0; i < intsList.Count; i++)
                {
                    var item = intsList[i];
                    string n = item != null ? _lyumaIntName?.GetValue(item) as string : null;
                    if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n)) map[n] = item;
                }
                for (int i = 0; i < payload.ints.Count; i++)
                {
                    var iv = payload.ints[i];
                    if (map.TryGetValue(iv.name, out var item))
                    {
                        _lyumaIntValue?.SetValue(item, iv.value);
                        snap.Ints[iv.name] = iv.value;
                    }
                }
            }

            if (payload.bools != null && payload.bools.Count > 0 && _lyumaBoolsField?.GetValue(rt) is IList boolsList)
            {
                var map = new Dictionary<string, object>(boolsList.Count, StringComparer.Ordinal);
                for (int i = 0; i < boolsList.Count; i++)
                {
                    var item = boolsList[i];
                    string n = item != null ? _lyumaBoolName?.GetValue(item) as string : null;
                    if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n)) map[n] = item;
                }
                for (int i = 0; i < payload.bools.Count; i++)
                {
                    var bv = payload.bools[i];
                    if (map.TryGetValue(bv.name, out var item))
                    {
                        _lyumaBoolValue?.SetValue(item, bv.value);
                        snap.Bools[bv.name] = bv.value;
                    }
                }
            }

            if (payload.builtins != null && payload.builtins.hasBuiltins)
            {
                ApplyLyumaBuiltins(rt, payload.builtins);
                snap.Builtins = ReadLyumaBuiltins(rt);
            }

            snap.HasBaseline = true;
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow();
        }

        // ---- Gesture Manager Integration ----

        private List<object> FindActiveGestureManagerModules()
        {
            var result = new List<object>();
            if (_gmType == null || _gmModuleField == null || _gmModuleVrc3Type == null) return result;

            var found = UnityEngine.Object.FindObjectsOfType(_gmType, false);
            if (found == null) return result;

            for (int i = 0; i < found.Length; i++)
            {
                var gm = found[i] as Component;
                if (gm == null || !gm.gameObject.activeInHierarchy) continue;
                var mod = _gmModuleField.GetValue(gm);
                if (mod != null && _gmModuleVrc3Type.IsInstanceOfType(mod))
                    result.Add(mod);
            }
            return result;
        }

        private string GetGmAvatarKey(object module)
        {
            if (module == null || _gmModuleAvatarField == null) return "";
            var avatarGo = _gmModuleAvatarField.GetValue(module) as GameObject;
            return avatarGo != null ? NormalizeAvatarKey(avatarGo.name) : "";
        }

        private void PollGestureManagerModule(object module, bool canEdit)
        {
            string key = GetGmAvatarKey(module);
            if (string.IsNullOrEmpty(key)) return;

            if (_gmModuleParamsField?.GetValue(module) is not IDictionary paramsDict) return;

            if (!_localSnapshots.TryGetValue(key, out var snap))
            {
                snap = new AvatarParamSnapshot { AvatarKey = key, EmulatorType = "gesture_manager" };
                _localSnapshots[key] = snap;
            }

            var deltaFloats = new List<Av3FloatParamDto>();
            var deltaInts = new List<Av3IntParamDto>();
            var deltaBools = new List<Av3BoolParamDto>();

            foreach (DictionaryEntry de in paramsDict)
            {
                string name = de.Key as string;
                var vrcParam = de.Value;
                if (string.IsNullOrEmpty(name) || vrcParam == null || _gmParamTypeField == null) continue;

                var pType = (AnimatorControllerParameterType)_gmParamTypeField.GetValue(vrcParam);
                if (pType == AnimatorControllerParameterType.Float && _gmParamFloatGetter != null)
                {
                    float val = ProtoMath.Safe((float)_gmParamFloatGetter.Invoke(vrcParam, null));
                    if (!snap.HasBaseline || !snap.Floats.TryGetValue(name, out float prev) || Mathf.Abs(val - prev) > FloatEpsilon)
                    {
                        snap.Floats[name] = val;
                        if (snap.HasBaseline) deltaFloats.Add(new Av3FloatParamDto { name = name, value = val });
                    }
                }
                else if (pType == AnimatorControllerParameterType.Int && _gmParamIntGetter != null)
                {
                    int val = (int)_gmParamIntGetter.Invoke(vrcParam, null);
                    if (!snap.HasBaseline || !snap.Ints.TryGetValue(name, out int prev) || val != prev)
                    {
                        snap.Ints[name] = val;
                        if (snap.HasBaseline) deltaInts.Add(new Av3IntParamDto { name = name, value = val });
                    }
                }
                else if (pType == AnimatorControllerParameterType.Bool && _gmParamBoolGetter != null)
                {
                    bool val = (bool)_gmParamBoolGetter.Invoke(vrcParam, null);
                    if (!snap.HasBaseline || !snap.Bools.TryGetValue(name, out bool prev) || val != prev)
                    {
                        snap.Bools[name] = val;
                        if (snap.HasBaseline) deltaBools.Add(new Av3BoolParamDto { name = name, value = val });
                    }
                }
            }

            if (!snap.HasBaseline)
            {
                snap.HasBaseline = true;
                return;
            }

            if (!canEdit) return;
            if (deltaFloats.Count == 0 && deltaInts.Count == 0 && deltaBools.Count == 0) return;

            _sendAv3?.Invoke(new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "state",
                emulatorType = "gesture_manager",
                avatarKey = key,
                inPlayMode = true,
                fullSync = false,
                floats = deltaFloats,
                ints = deltaInts,
                bools = deltaBools
            }, "");
        }

        private Av3SyncPayload CaptureFullGmPayload(object module, out string key)
        {
            key = GetGmAvatarKey(module);
            if (string.IsNullOrEmpty(key)) return null;
            if (_gmModuleParamsField?.GetValue(module) is not IDictionary paramsDict) return null;

            var payload = new Av3SyncPayload
            {
                peerId = _getPeerId?.Invoke() ?? "",
                displayName = CollabSettings.DisplayName,
                action = "state",
                emulatorType = "gesture_manager",
                avatarKey = key,
                inPlayMode = true,
                fullSync = true
            };

            foreach (DictionaryEntry de in paramsDict)
            {
                string name = de.Key as string;
                var vrcParam = de.Value;
                if (string.IsNullOrEmpty(name) || vrcParam == null || _gmParamTypeField == null) continue;

                var pType = (AnimatorControllerParameterType)_gmParamTypeField.GetValue(vrcParam);
                if (pType == AnimatorControllerParameterType.Float && _gmParamFloatGetter != null)
                    payload.floats.Add(new Av3FloatParamDto { name = name, value = ProtoMath.Safe((float)_gmParamFloatGetter.Invoke(vrcParam, null)) });
                else if (pType == AnimatorControllerParameterType.Int && _gmParamIntGetter != null)
                    payload.ints.Add(new Av3IntParamDto { name = name, value = (int)_gmParamIntGetter.Invoke(vrcParam, null) });
                else if (pType == AnimatorControllerParameterType.Bool && _gmParamBoolGetter != null)
                    payload.bools.Add(new Av3BoolParamDto { name = name, value = (bool)_gmParamBoolGetter.Invoke(vrcParam, null) });
            }

            return payload;
        }

        private void ApplyRemoteToGm(object module, Av3SyncPayload payload)
        {
            string key = GetGmAvatarKey(module);
            if (_gmModuleParamsField?.GetValue(module) is not IDictionary paramsDict) return;

            if (!_localSnapshots.TryGetValue(key, out var snap))
            {
                snap = new AvatarParamSnapshot { AvatarKey = key, EmulatorType = "gesture_manager" };
                _localSnapshots[key] = snap;
            }

            if (payload.floats != null && _gmParamSetFloat != null)
            {
                for (int i = 0; i < payload.floats.Count; i++)
                {
                    var f = payload.floats[i];
                    if (paramsDict.Contains(f.name))
                    {
                        float safeVal = ProtoMath.Safe(f.value);
                        try { _gmParamSetFloat.Invoke(paramsDict[f.name], new object[] { module, safeVal, null }); } catch { }
                        snap.Floats[f.name] = safeVal;
                    }
                }
            }
            if (payload.ints != null && _gmParamSetInt != null)
            {
                for (int i = 0; i < payload.ints.Count; i++)
                {
                    var iv = payload.ints[i];
                    if (paramsDict.Contains(iv.name))
                    {
                        try { _gmParamSetInt.Invoke(paramsDict[iv.name], new object[] { module, iv.value, null }); } catch { }
                        snap.Ints[iv.name] = iv.value;
                    }
                }
            }
            if (payload.bools != null && _gmParamSetBool != null)
            {
                for (int i = 0; i < payload.bools.Count; i++)
                {
                    var bv = payload.bools[i];
                    if (paramsDict.Contains(bv.name))
                    {
                        try { _gmParamSetBool.Invoke(paramsDict[bv.name], new object[] { module, bv.value, null }); } catch { }
                        snap.Bools[bv.name] = bv.value;
                    }
                }
            }

            // Cross-emulator builtins (e.g. Lyuma -> Gesture Manager)
            if (payload.builtins != null && payload.builtins.hasBuiltins)
            {
                ApplyBuiltinToGmParam(paramsDict, module, "Viseme", payload.builtins.visemeIdx);
                ApplyBuiltinToGmParam(paramsDict, module, "Voice", payload.builtins.voice);
                ApplyBuiltinToGmParam(paramsDict, module, "GestureLeft", payload.builtins.gestureLeftIdx);
                ApplyBuiltinToGmParam(paramsDict, module, "GestureLeftWeight", payload.builtins.gestureLeftWeight);
                ApplyBuiltinToGmParam(paramsDict, module, "GestureRight", payload.builtins.gestureRightIdx);
                ApplyBuiltinToGmParam(paramsDict, module, "GestureRightWeight", payload.builtins.gestureRightWeight);
                ApplyBuiltinToGmParam(paramsDict, module, "Grounded", payload.builtins.grounded);
                ApplyBuiltinToGmParam(paramsDict, module, "Seated", payload.builtins.seated);
                ApplyBuiltinToGmParam(paramsDict, module, "AFK", payload.builtins.afk);
                ApplyBuiltinToGmParam(paramsDict, module, "TrackingType", payload.builtins.trackingTypeIdx);
                ApplyBuiltinToGmParam(paramsDict, module, "VRMode", payload.builtins.vrMode ? 1 : 0);
                ApplyBuiltinToGmParam(paramsDict, module, "MuteSelf", payload.builtins.muteSelf);
                ApplyBuiltinToGmParam(paramsDict, module, "Earmuffs", payload.builtins.earmuffs);
                ApplyBuiltinToGmParam(paramsDict, module, "InStation", payload.builtins.inStation);
            }

            snap.HasBaseline = true;
            SceneView.RepaintAll();
        }

        private void ApplyBuiltinToGmParam(IDictionary paramsDict, object module, string name, float val)
        {
            if (_gmParamSetFloat == null || !paramsDict.Contains(name)) return;
            try { _gmParamSetFloat.Invoke(paramsDict[name], new object[] { module, ProtoMath.Safe(val), null }); } catch { }
        }

        private void ApplyBuiltinToGmParam(IDictionary paramsDict, object module, string name, int val)
        {
            if (_gmParamSetInt == null || !paramsDict.Contains(name)) return;
            try { _gmParamSetInt.Invoke(paramsDict[name], new object[] { module, val, null }); } catch { }
        }

        private void ApplyBuiltinToGmParam(IDictionary paramsDict, object module, string name, bool val)
        {
            if (_gmParamSetBool == null || !paramsDict.Contains(name)) return;
            try { _gmParamSetBool.Invoke(paramsDict[name], new object[] { module, val, null }); } catch { }
        }

        // ---- Dispatch & Reset Helpers ----

        private void ApplyRemoteStateToEmulators(Av3SyncPayload payload, List<Component> lyumaRuntimes, List<object> gmModules)
        {
            string targetKey = NormalizeAvatarKey(payload.avatarKey);
            bool applied = false;

            for (int i = 0; i < lyumaRuntimes.Count; i++)
            {
                string rtKey = GetLyumaAvatarKey(lyumaRuntimes[i]);
                if (string.IsNullOrEmpty(targetKey) || string.Equals(rtKey, targetKey, StringComparison.Ordinal))
                {
                    ApplyRemoteToLyuma(lyumaRuntimes[i], payload);
                    applied = true;
                }
            }
            if (!applied && lyumaRuntimes.Count == 1)
            {
                ApplyRemoteToLyuma(lyumaRuntimes[0], payload);
                applied = true;
            }

            bool appliedGm = false;
            for (int i = 0; i < gmModules.Count; i++)
            {
                string gmKey = GetGmAvatarKey(gmModules[i]);
                if (string.IsNullOrEmpty(targetKey) || string.Equals(gmKey, targetKey, StringComparison.Ordinal))
                {
                    ApplyRemoteToGm(gmModules[i], payload);
                    appliedGm = true;
                }
            }
            if (!appliedGm && gmModules.Count == 1 && !applied)
            {
                ApplyRemoteToGm(gmModules[0], payload);
            }
        }

        private void ResetLocalEmulators(string avatarKey)
        {
            string targetKey = NormalizeAvatarKey(avatarKey);

            var lyumaRuntimes = FindLocalLyumaRuntimes();
            for (int i = 0; i < lyumaRuntimes.Count; i++)
            {
                string rtKey = GetLyumaAvatarKey(lyumaRuntimes[i]);
                if (string.IsNullOrEmpty(targetKey) || string.Equals(rtKey, targetKey, StringComparison.Ordinal))
                {
                    _lyumaResetAvatarField?.SetValue(lyumaRuntimes[i], true);
                }
            }

            var gmModules = FindActiveGestureManagerModules();
            for (int i = 0; i < gmModules.Count; i++)
            {
                string gmKey = GetGmAvatarKey(gmModules[i]);
                if (string.IsNullOrEmpty(targetKey) || string.Equals(gmKey, targetKey, StringComparison.Ordinal))
                {
                    try { _gmModuleResetMethod?.Invoke(gmModules[i], null); } catch { }
                }
            }

            _localSnapshots.Clear();
        }

        private void UpdateSnapshotFromPayload(string key, string emulatorType, Av3SyncPayload payload)
        {
            if (string.IsNullOrEmpty(key) || payload == null) return;
            if (!_localSnapshots.TryGetValue(key, out var snap))
            {
                snap = new AvatarParamSnapshot { AvatarKey = key, EmulatorType = emulatorType };
                _localSnapshots[key] = snap;
            }
            if (payload.floats != null)
                for (int i = 0; i < payload.floats.Count; i++)
                    snap.Floats[payload.floats[i].name] = payload.floats[i].value;
            if (payload.ints != null)
                for (int i = 0; i < payload.ints.Count; i++)
                    snap.Ints[payload.ints[i].name] = payload.ints[i].value;
            if (payload.bools != null)
                for (int i = 0; i < payload.bools.Count; i++)
                    snap.Bools[payload.bools[i].name] = payload.bools[i].value;
            if (payload.builtins != null && payload.builtins.hasBuiltins)
                snap.Builtins = payload.builtins;
            snap.HasBaseline = true;
        }

        // ---- Reflection Setup & Utility ----

        private void EnsureReflection()
        {
            if (_reflectionResolved) return;
            _reflectionResolved = true;

            const BindingFlags PubInst = BindingFlags.Public | BindingFlags.Instance;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                var asm = assemblies[i];
                if (_lyumaRuntimeType == null)
                {
                    var rt = asm.GetType("Lyuma.Av3Emulator.Runtime.LyumaAv3Runtime");
                    if (rt != null)
                    {
                        _lyumaRuntimeType = rt;
                        _lyumaFloatsField = rt.GetField("Floats", PubInst);
                        _lyumaIntsField = rt.GetField("Ints", PubInst);
                        _lyumaBoolsField = rt.GetField("Bools", PubInst);
                        _lyumaIsMirrorField = rt.GetField("IsMirrorClone", PubInst);
                        _lyumaIsShadowField = rt.GetField("IsShadowClone", PubInst);
                        _lyumaSyncSourceField = rt.GetField("AvatarSyncSource", PubInst);
                        _lyumaSourcePathField = rt.GetField("SourceObjectPath", PubInst);
                        _lyumaAvadescField = rt.GetField("avadesc", PubInst);
                        _lyumaResetAvatarField = rt.GetField("ResetAvatar", PubInst);

                        _lyumaVisemeField = rt.GetField("Viseme", PubInst);
                        _lyumaVisemeIdxField = rt.GetField("VisemeIdx", PubInst);
                        _lyumaVoiceField = rt.GetField("Voice", PubInst);
                        _lyumaGestureLeftField = rt.GetField("GestureLeft", PubInst);
                        _lyumaGestureLeftIdxField = rt.GetField("GestureLeftIdx", PubInst);
                        _lyumaGestureLeftWeightField = rt.GetField("GestureLeftWeight", PubInst);
                        _lyumaGestureRightField = rt.GetField("GestureRight", PubInst);
                        _lyumaGestureRightIdxField = rt.GetField("GestureRightIdx", PubInst);
                        _lyumaGestureRightWeightField = rt.GetField("GestureRightWeight", PubInst);
                        _lyumaVelocityField = rt.GetField("Velocity", PubInst);
                        _lyumaAngularYField = rt.GetField("AngularY", PubInst);
                        _lyumaUprightField = rt.GetField("Upright", PubInst);
                        _lyumaGroundedField = rt.GetField("Grounded", PubInst);
                        _lyumaSeatedField = rt.GetField("Seated", PubInst);
                        _lyumaAfkField = rt.GetField("AFK", PubInst);
                        _lyumaTrackingTypeField = rt.GetField("TrackingType", PubInst);
                        _lyumaTrackingTypeIdxField = rt.GetField("TrackingTypeIdx", PubInst);
                        _lyumaVrModeField = rt.GetField("VRMode", PubInst);
                        _lyumaMuteSelfField = rt.GetField("MuteSelf", PubInst);
                        _lyumaEarmuffsField = rt.GetField("Earmuffs", PubInst);
                        _lyumaInStationField = rt.GetField("InStation", PubInst);
                        _lyumaAvatarHeightField = rt.GetField("AvatarHeight", PubInst);

                        var floatParamType = rt.GetNestedType("FloatParam", BindingFlags.Public | BindingFlags.NonPublic);
                        if (floatParamType != null)
                        {
                            _lyumaFloatName = floatParamType.GetField("name", AnyInst);
                            _lyumaFloatExportedProp = floatParamType.GetProperty("exportedValue", AnyInst);
                            _lyumaFloatValue = floatParamType.GetField("value", AnyInst);
                            _lyumaFloatExprValue = floatParamType.GetField("expressionValue", AnyInst);
                            _lyumaFloatLastExprValue = floatParamType.GetField("lastExpressionValue_", AnyInst);
                        }
                        var intParamType = rt.GetNestedType("IntParam", BindingFlags.Public | BindingFlags.NonPublic);
                        if (intParamType != null)
                        {
                            _lyumaIntName = intParamType.GetField("name", AnyInst);
                            _lyumaIntValue = intParamType.GetField("value", AnyInst);
                        }
                        var boolParamType = rt.GetNestedType("BoolParam", BindingFlags.Public | BindingFlags.NonPublic);
                        if (boolParamType != null)
                        {
                            _lyumaBoolName = boolParamType.GetField("name", AnyInst);
                            _lyumaBoolValue = boolParamType.GetField("value", AnyInst);
                        }
                    }
                }

                if (_gmType == null)
                {
                    var gm = asm.GetType("BlackStartX.GestureManager.GestureManager");
                    if (gm != null)
                    {
                        _gmType = gm;
                        _gmModuleField = gm.GetField("Module", PubInst);
                    }
                }

                if (_gmModuleVrc3Type == null)
                {
                    var mod = asm.GetType("BlackStartX.GestureManager.Editor.Modules.Vrc3.ModuleVrc3");
                    if (mod != null)
                    {
                        _gmModuleVrc3Type = mod;
                        _gmModuleParamsField = mod.GetField("Params", PubInst);
                        _gmModuleAvatarField = mod.GetField("Avatar", PubInst);
                        _gmModuleResetMethod = mod.GetMethod("ResetAvatar", PubInst, null, Type.EmptyTypes, null);

                        var vp = asm.GetType("BlackStartX.GestureManager.Editor.Modules.Vrc3.Params.Vrc3Param");
                        if (vp != null)
                        {
                            _gmParamNameField = vp.GetField("Name", PubInst);
                            _gmParamTypeField = vp.GetField("Type", PubInst);
                            _gmParamFloatGetter = vp.GetMethod("FloatValue", PubInst, null, Type.EmptyTypes, null);
                            _gmParamIntGetter = vp.GetMethod("IntValue", PubInst, null, Type.EmptyTypes, null);
                            _gmParamBoolGetter = vp.GetMethod("BoolValue", PubInst, null, Type.EmptyTypes, null);
                            _gmParamSetFloat = vp.GetMethod("Set", PubInst, null, new[] { mod, typeof(float), typeof(object) }, null);
                            _gmParamSetInt = vp.GetMethod("Set", PubInst, null, new[] { mod, typeof(int), typeof(object) }, null);
                            _gmParamSetBool = vp.GetMethod("Set", PubInst, null, new[] { mod, typeof(bool), typeof(object) }, null);
                        }
                    }
                }
            }
        }

        private static string NormalizeAvatarKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim().Trim('/');
            const string LyumaSuffix = " - AVATAR EMULATOR CONTROL";
            int idx = s.LastIndexOf('/');
            if (idx >= 0 && idx < s.Length - 1)
                s = s.Substring(idx + 1);
            if (s.EndsWith(LyumaSuffix, StringComparison.Ordinal))
                s = s.Substring(0, s.Length - LyumaSuffix.Length).Trim();
            if (s.EndsWith("(Clone)", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - "(Clone)".Length).Trim();
            return s;
        }

        private static void SetEnumSafe(FieldInfo field, object target, int intVal)
        {
            try
            {
                if (field.FieldType.IsEnum)
                    field.SetValue(target, Enum.ToObject(field.FieldType, intVal));
            }
            catch { }
        }

        private static bool BuiltinsEqual(Av3BuiltinStateDto a, Av3BuiltinStateDto b)
        {
            if (a == null || b == null) return a == b;
            if (a.hasBuiltins != b.hasBuiltins) return false;
            if (!a.hasBuiltins) return true;

            if (a.visemeIdx != b.visemeIdx) return false;
            if (Mathf.Abs(a.voice - b.voice) > FloatEpsilon) return false;
            if (a.gestureLeftIdx != b.gestureLeftIdx) return false;
            if (Mathf.Abs(a.gestureLeftWeight - b.gestureLeftWeight) > FloatEpsilon) return false;
            if (a.gestureRightIdx != b.gestureRightIdx) return false;
            if (Mathf.Abs(a.gestureRightWeight - b.gestureRightWeight) > FloatEpsilon) return false;
            if (Mathf.Abs(a.angularY - b.angularY) > FloatEpsilon) return false;
            if (Mathf.Abs(a.upright - b.upright) > FloatEpsilon) return false;
            if (a.grounded != b.grounded) return false;
            if (a.seated != b.seated) return false;
            if (a.afk != b.afk) return false;
            if (a.trackingTypeIdx != b.trackingTypeIdx) return false;
            if (a.vrMode != b.vrMode) return false;
            if (a.muteSelf != b.muteSelf) return false;
            if (a.earmuffs != b.earmuffs) return false;
            if (a.inStation != b.inStation) return false;
            if (Mathf.Abs(a.avatarHeight - b.avatarHeight) > FloatEpsilon) return false;

            if (a.velocity == null || b.velocity == null || a.velocity.Length < 3 || b.velocity.Length < 3)
                return false;
            for (int i = 0; i < 3; i++)
            {
                if (Mathf.Abs(a.velocity[i] - b.velocity[i]) > FloatEpsilon)
                    return false;
            }
            return true;
        }
    }
}
