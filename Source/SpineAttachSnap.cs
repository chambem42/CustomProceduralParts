using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CustomProceduralParts
{
    // Surface attachment onto a Spine with the editor's angle snap on. Stock snapping (EditorLogic.checkAttach) takes
    // the parent for a body of revolution round its own origin and up axis: it finds the surface along the line from
    // the origin through the cursor's hit (FindPartSurface) and puts the part at that radius at the snapped bearing.
    // A Spine is not round, and its origin need not be inside it (a hull's sits on its deck), so a part lands off the
    // skin, sunk into it or turned along the spine. On a Spine the part goes where the cursor's ray hits, flat on that
    // face, as it does with the snap off. Other parents keep the stock snap.
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class SpineAttachSnap : MonoBehaviour
    {
        private static FieldInfo _hit, _mode, _parent, _position, _rotation;

        private void Awake()
        {
            try
            {
                Type attT = typeof(EditorLogic).Assembly.GetType("Attachment");
                _hit = AccessTools.Field(typeof(EditorLogic), "hit");
                _mode = AccessTools.Field(attT, "mode");
                _parent = AccessTools.Field(attT, "potentialParent");
                _position = AccessTools.Field(attT, "position");
                _rotation = AccessTools.Field(attT, "rotation");
                MethodInfo check = AccessTools.Method(typeof(EditorLogic), "checkAttach", new[] { typeof(Part) });
                if (attT == null || _hit == null || _mode == null || _parent == null || _position == null || _rotation == null || check == null)
                {
                    Debug.LogWarning("[CustomProceduralParts] EditorLogic.checkAttach or its Attachment not found: angle snap stays stock on Spines");
                    return;
                }
                new Harmony("CustomProceduralParts.SpineAttachSnap").Patch(check, postfix: new HarmonyMethod(typeof(SpineAttachSnap), nameof(Postfix)));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        private static void Postfix(EditorLogic __instance, Part selPart, object __result)
        {
            if (!GameSettings.VAB_USE_ANGLE_SNAP || __result == null || selPart == null || selPart.srfAttachNode == null) return;
            if ((AttachModes)_mode.GetValue(__result) != AttachModes.SRF_ATTACH || !(_parent.GetValue(__result) is Part parent)) return;
            if (!IsSpine(parent)) return;
            var hit = (RaycastHit)_hit.GetValue(__instance);
            if (hit.collider == null || FlightGlobals.GetPartUpwardsCached(hit.collider.gameObject) != parent) return;
            // stock's own placement with the snap off
            Quaternion rotation = Quaternion.LookRotation(hit.normal, parent.transform.rotation * Vector3.up) *
                                  Quaternion.LookRotation(selPart.srfAttachNode.orientation, Vector3.up);
            _rotation.SetValue(__result, rotation);
            _position.SetValue(__result, hit.point - rotation * selPart.attRotation * selPart.srfAttachNode.position);
        }

        internal static bool IsSpine(Part p)
        {
            foreach (PartModule m in p.Modules)
                if (m is ProceduralShapeSpine s) return s.PPart != null && s.PPart.CurrentShape == s;
            return false;
        }
    }
}
