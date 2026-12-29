using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// High-frequency Transform broadcaster (~25Hz while dragging) with smooth remote interpolation.
    /// </summary>
    public sealed class TransformSyncHandler
    {
        private readonly NetIdRegistry _registry;
        private readonly Action<string, object> _sendMutation;

        private struct TrsState
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;

            public static TrsState From(Transform t) => new TrsState
            {
                Pos = t.localPosition,
                Rot = t.localRotation,
                Scale = t.localScale
            };

            public bool ApproxEquals(TrsState other)
            {
                return (Pos - other.Pos).sqrMagnitude < 1e-8f
                    && Quaternion.Angle(Rot, other.Rot) < 0.01f
                    && (Scale - other.Scale).sqrMagnitude < 1e-8f;
            }
        }

        private struct RemoteLerpTarget
        {
            public Transform Target;
            public TrsState Goal;
            public double ReceivedAt;
        }

        private readonly Dictionary<int, TrsState> _lastSent = new Dictionary<int, TrsState>(128);
        private readonly HashSet<int> _dirtyTransforms = new HashSet<int>();
        private readonly Dictionary<string, RemoteLerpTarget> _remoteTargets = new Dictionary<string, RemoteLerpTarget>(32);

        private double _lastSendTime;
        private double _lastTickTime;

        public TransformSyncHandler(NetIdRegistry registry, Action<string, object> sendMutation)
        {
            _registry = registry;
            _sendMutation = sendMutation;
        }

        public void Clear()
        {
            _lastSent.Clear();
            _dirtyTransforms.Clear();
            _remoteTargets.Clear();
        }

        public void MarkDirty(Transform t)
        {
            if (t == null || NetIdRegistry.ShouldIgnore(t.gameObject)) return;
            _dirtyTransforms.Add(t.GetInstanceID());
        }

        public void OnUndoPostprocess(UndoPropertyModification[] modifications)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.SyncTransforms || modifications == null)
                return;

            for (int i = 0; i < modifications.Length; i++)
            {
                if (modifications[i].currentValue?.target is Transform t)
                {
                    MarkDirty(t);
                }
            }
        }

        public void Tick(double editorTime)
        {
            float dt = _lastTickTime > 0 ? Mathf.Clamp((float)(editorTime - _lastTickTime), 0.001f, 0.1f) : 0.016f;
            _lastTickTime = editorTime;

            ApplyRemoteInterpolations(editorTime, dt);

            if (EchoGuard.IsApplyingRemote || !CollabSettings.SyncTransforms)
                return;

            double interval = 1.0 / Mathf.Max(5f, CollabSettings.TransformSendRateHz);
            if (editorTime - _lastSendTime < interval)
                return;
            _lastSendTime = editorTime;

            // Watch currently selected GameObjects + any explicitly dirty transforms
            var candidates = new HashSet<Transform>();
            var selected = Selection.transforms;
            if (selected != null)
            {
                for (int i = 0; i < selected.Length; i++)
                {
                    if (selected[i] != null && !NetIdRegistry.ShouldIgnore(selected[i].gameObject))
                        candidates.Add(selected[i]);
                }
            }

            foreach (int inst in _dirtyTransforms)
            {
                if (EditorUtility.InstanceIDToObject(inst) is Transform t && !NetIdRegistry.ShouldIgnore(t.gameObject))
                    candidates.Add(t);
            }
            _dirtyTransforms.Clear();

            if (candidates.Count == 0) return;

            List<TransformItemDto> batch = null;
            foreach (var t in candidates)
            {
                int inst = t.GetInstanceID();
                var cur = TrsState.From(t);

                if (_lastSent.TryGetValue(inst, out var prev) && cur.ApproxEquals(prev))
                    continue;

                _lastSent[inst] = cur;
                string netId = _registry.GetOrCreateNetId(t.gameObject);
                if (string.IsNullOrEmpty(netId)) continue;

                // Local user took control of this transform -> cancel remote lerp on it
                _remoteTargets.Remove(netId);

                if (batch == null) batch = new List<TransformItemDto>(candidates.Count);
                batch.Add(new TransformItemDto
                {
                    netId = netId,
                    localPos = ProtoMath.ToArray(cur.Pos),
                    localRot = ProtoMath.ToArray(cur.Rot),
                    localScale = ProtoMath.ToArray(cur.Scale)
                });
            }

            if (batch != null && batch.Count > 0)
            {
                _sendMutation?.Invoke(MessageTypes.TransformUpdate, new TransformUpdatePayload { items = batch });
            }
        }

        public void ApplyRemoteUpdate(TransformUpdatePayload payload)
        {
            if (payload == null || payload.items == null) return;

            double now = EditorApplication.timeSinceStartup;
            for (int i = 0; i < payload.items.Count; i++)
            {
                var item = payload.items[i];
                var go = _registry.GetGameObject(item.netId);
                if (go == null) continue;

                var goal = new TrsState
                {
                    Pos = ProtoMath.ToVector3(item.localPos),
                    Rot = ProtoMath.ToQuaternion(item.localRot),
                    Scale = ProtoMath.ToVector3(item.localScale)
                };

                _remoteTargets[item.netId] = new RemoteLerpTarget
                {
                    Target = go.transform,
                    Goal = goal,
                    ReceivedAt = now
                };
            }
        }

        public void RecordBaseline(Transform t)
        {
            if (t == null) return;
            _lastSent[t.GetInstanceID()] = TrsState.From(t);
        }

        private void ApplyRemoteInterpolations(double now, float dt)
        {
            if (_remoteTargets.Count == 0) return;

            List<string> finished = null;
            bool anyMoved = false;
            float lerpFactor = 1f - Mathf.Exp(-25f * dt); // snappy ~60ms smoothing

            using (EchoGuard.BeginRemoteApply())
            {
                foreach (var kv in _remoteTargets)
                {
                    var entry = kv.Value;
                    if (entry.Target == null)
                    {
                        if (finished == null) finished = new List<string>();
                        finished.Add(kv.Key);
                        continue;
                    }

                    var t = entry.Target;
                    var cur = TrsState.From(t);
                    bool snap = (now - entry.ReceivedAt > 0.15) || cur.ApproxEquals(entry.Goal);

                    if (snap)
                    {
                        t.localPosition = entry.Goal.Pos;
                        t.localRotation = entry.Goal.Rot;
                        t.localScale = entry.Goal.Scale;
                        if (PrefabUtility.IsPartOfPrefabInstance(t))
                            PrefabUtility.RecordPrefabInstancePropertyModifications(t);

                        _lastSent[t.GetInstanceID()] = entry.Goal;
                        if (finished == null) finished = new List<string>();
                        finished.Add(kv.Key);
                    }
                    else
                    {
                        t.localPosition = Vector3.Lerp(t.localPosition, entry.Goal.Pos, lerpFactor);
                        t.localRotation = Quaternion.Slerp(t.localRotation, entry.Goal.Rot, lerpFactor);
                        t.localScale = Vector3.Lerp(t.localScale, entry.Goal.Scale, lerpFactor);
                        _lastSent[t.GetInstanceID()] = TrsState.From(t);
                    }

                    anyMoved = true;
                }
            }

            if (finished != null)
            {
                for (int i = 0; i < finished.Count; i++)
                    _remoteTargets.Remove(finished[i]);
            }

            if (anyMoved)
            {
                SceneView.RepaintAll();
            }
        }
    }
}
