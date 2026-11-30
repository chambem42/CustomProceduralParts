using System;
using System.IO;
using UnityEngine;

namespace CustomProceduralParts
{
    // The Spine's display and handling options (the Spine Options window) and the section editor's mirror
    // toggles, the same for every Spine part: PluginData/SpineOptions.cfg. A part's own option (points per
    // section) is a field on the part.
    public static class SpineSettings
    {
        private const string ModTag = "[SpineSettings]";

        private static SpineHandleVis _handleVis = SpineHandleVis.Active;
        private static bool _clickBeforeDrag = true, _showOutlines;
        private static bool _mirrorLR, _mirrorTB;

        public static SpineHandleVis HandleVis { get { EnsureLoaded(); return _handleVis; } private set => _handleVis = value; }
        public static bool ClickBeforeDrag { get { EnsureLoaded(); return _clickBeforeDrag; } private set => _clickBeforeDrag = value; }
        public static bool ShowOutlines { get { EnsureLoaded(); return _showOutlines; } private set => _showOutlines = value; }
        // The mirrors last ticked in the section editor; it turns them on again for each section they fit.
        public static bool MirrorLR { get { EnsureLoaded(); return _mirrorLR; } }
        public static bool MirrorTB { get { EnsureLoaded(); return _mirrorTB; } }

        // The least space the editor keeps between neighbouring nodes (the position slider, the handles' drag, Add
        // node), a share of the part's length. 1% was fixed: 1.5 m on a 150 m hull, where a script-made hull's
        // nodes may be centimetres apart and then couldn't be moved. 0: none (a hair, NodeGapFloor, still kept).
        public static readonly float[] NodeGapChoices = { 0.01f, 0.001f, 0.0001f, 0f };
        public const float NodeGapFloor = 1e-6f;
        private static float _minNodeGap = 0.01f;
        public static float MinNodeGap { get { EnsureLoaded(); return _minNodeGap; } }
        // the gap the clamps use
        public static float NodeGap => Mathf.Max(MinNodeGap, NodeGapFloor);

        public static void SetMinNodeGap(float gap)
        {
            EnsureLoaded();
            gap = Mathf.Clamp(gap, 0f, 0.05f);
            if (gap == _minNodeGap) return;
            _minNodeGap = gap;
            Version++;
            Save();
        }

        // Bumps on every change, for anything drawn from the options (the outlines).
        public static int Version { get; private set; }

        private static bool _loaded;

        private static string FilePath =>
            Path.Combine(KSPUtil.ApplicationRootPath, "GameData", "CustomProceduralParts", "PluginData", "SpineOptions.cfg");

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(FilePath)) return;
                ConfigNode n = ConfigNode.Load(FilePath)?.GetNode("SPINE_OPTIONS");
                if (n == null) return;
                HandleVis = ProceduralShapeSpine.ParseEnum(n.GetValue("handles"), SpineHandleVis.Active);
                if (bool.TryParse(n.GetValue("clickBeforeDrag"), out bool click)) ClickBeforeDrag = click;
                if (bool.TryParse(n.GetValue("showOutlines"), out bool outlines)) ShowOutlines = outlines;
                if (bool.TryParse(n.GetValue("mirrorLeftRight"), out bool lr)) _mirrorLR = lr;
                if (bool.TryParse(n.GetValue("mirrorTopBottom"), out bool tb)) _mirrorTB = tb;
                if (float.TryParse(n.GetValue("minNodeGap"), System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out float gap))
                    _minNodeGap = Mathf.Clamp(gap, 0f, 0.05f);
            }
            catch (Exception e) { Debug.LogError($"{ModTag} loading {FilePath}: {e}"); }
        }

        public static void Set(SpineHandleVis handles, bool clickBeforeDrag, bool showOutlines)
        {
            EnsureLoaded();
            if (handles == HandleVis && clickBeforeDrag == ClickBeforeDrag && showOutlines == ShowOutlines) return;
            HandleVis = handles;
            ClickBeforeDrag = clickBeforeDrag;
            ShowOutlines = showOutlines;
            Version++;
            Save();
        }

        public static void SetMirror(bool lr, bool tb)
        {
            EnsureLoaded();
            if (lr == _mirrorLR && tb == _mirrorTB) return;
            _mirrorLR = lr;
            _mirrorTB = tb;
            Save();
        }

        private static void Save()
        {
            try
            {
                var root = new ConfigNode();
                ConfigNode n = root.AddNode("SPINE_OPTIONS");
                n.AddValue("handles", HandleVis.ToString());
                n.AddValue("clickBeforeDrag", ClickBeforeDrag);
                n.AddValue("showOutlines", ShowOutlines);
                n.AddValue("mirrorLeftRight", _mirrorLR);
                n.AddValue("mirrorTopBottom", _mirrorTB);
                n.AddValue("minNodeGap", _minNodeGap.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                root.Save(FilePath);
            }
            catch (Exception e) { Debug.LogError($"{ModTag} saving {FilePath}: {e}"); }
        }
    }
}
