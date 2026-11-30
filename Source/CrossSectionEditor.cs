using System.Collections.Generic;
using UnityEngine;

namespace CustomProceduralParts
{
    // "Edit Cross Sections" dialog (editor only). Pick a section from the dropdown (built-ins, the shared
    // list, and the craft's own sections), drag its vertices on the grid, then Save or Save As. Save As goes
    // to the shared list (every craft's Section lists); Save on a craft section updates the craft's copy.
    public class CrossSectionEditor : MonoBehaviour
    {
        private static CrossSectionEditor _instance;

        // The Spine gizmo ignores the mouse while it's over this window.
        public static bool MouseOverWindow => _instance != null && _instance._mouseOver;

        // `craft`: the section is the craft's own copy (a node's pinned one), not the shared list's.
        public static void Open(CrossSection section, bool craft)
        {
            if (_instance == null)
                _instance = new GameObject("SpineCrossSectionEditor").AddComponent<CrossSectionEditor>();
            _instance.Select(section, craft);
        }

        // A Spine's selected node (or its section) changed: show that section, unless the open one has
        // unsaved edits (those stay until saved or reverted).
        public static void FollowNode(CrossSection section, bool craft)
        {
            if (_instance == null || _instance._dirty) return;
            if (section == _instance._cs) return;
            _instance.Select(section, craft);
            _instance._dropOpen = false;
        }

        // Which sources the dropdown lists (kept between openings).
        private static bool _showBuiltIn = true, _showShared = true, _showCraft = true;

        private const string LockId = "SpineCrossSectionEditor";
        private const float MinGridPx = 200f, MaxGridPx = 1200f;
        private const float ViewHalf = 1.15f;       // unit box is [-1,1]; a margin around it
        private const float HitPx = 8f;
        private static readonly float[] GridSteps = { 0.5f, 0.25f, 0.2f, 0.125f, 0.1f, 0.0625f, 0.05f, 0.025f, 0.0125f, 0.01f, 0.005f, 0.0025f, 0.001f };
        // The plot's view: zoomed by _zoom (1: the box and its margin fill the plot) about the unit-space point at the
        // plot's middle (_center). The mouse wheel zooms about the pointer; dragging where there's no vertex pans.
        private const float MinZoom = 0.5f, MaxZoom = 500f, ZoomStep = 1.2f;
        private float _zoom = 1f;
        private Vector2 _center;
        private bool _panning;

        private Rect _win = new Rect(320f, 90f, 440f, 10f);
        private readonly int _winId = "SpineCrossSectionEditor".GetHashCode();
        private bool _mouseOver;
        private bool _locked;
        private bool _typing;   // the Save-as field has keyboard focus
        private const string SaveAsControl = "SpineSaveAsName";

        private string _current;
        private CrossSection _cs;   // the section opened (_current is its name)
        private bool _craft;        // ... the craft's own copy, not the shared list's
        private List<Vector2> _verts = new List<Vector2>();
        private bool _dirty;
        private bool _dropOpen;
        private Vector2 _dropScroll;
        private bool _snap = true;
        private int _gridIdx = 3;
        private int _drag = -1;
        private string _saveAsName = "";
        private string _status = "";
        private bool _statusErr;
        private string _confirm;   // armed "Delete" / "Overwrite:<name>" awaiting a second click

        private Rect _gridRect;

        // Kept between openings. The grid stretches freely: tracing a part on screen means fitting the box to
        // its cross-section, whatever its aspect (the saved section is fitted to the box either way).
        private static float _gridW = 400f, _gridH = 400f;
        private static float _bgAlpha = 1f;   // the plot's background; low to see the scene behind it
        private bool _resizing;

        // Mirror editing (SectionSymmetry): the master chain, and per polygon vertex its chain index and flips.
        private bool _mirrorLR, _mirrorTB;
        private List<Vector2> _chain;
        private readonly List<int> _mapM = new List<int>(), _mapF = new List<int>();
        private bool Mirroring => _chain != null;

        // Straight-middle stretch (SectionGeometry.StretchMiddle): the slider reshapes the polygon as it was when the
        // slider left 0, so dragging it back and forth doesn't compound. Any other edit starts again from there.
        private float _stretch;
        private List<Vector2> _stretchBase;

        internal bool SetStretch(float s)
        {
            if (s == _stretch) return true;
            if (_stretchBase == null) _stretchBase = new List<Vector2>(_verts);
            List<Vector2> r = SectionGeometry.StretchMiddle(_stretchBase, s);
            string err = r.Count > ProceduralShapeSpine.MaxSectionVerts ? $"Stretched, it would need more than {ProceduralShapeSpine.MaxSectionVerts} vertices."
                       : SectionGeometry.Validate(r);
            List<Vector2> c = null;
            if (err == null && Mirroring)
            {
                c = SectionSymmetry.Chain(r, _mirrorLR, _mirrorTB, SectionSymmetry.MaxChain(_mirrorLR, _mirrorTB, ProceduralShapeSpine.MaxSectionVerts));
                if (c == null) err = "Stretched, it doesn't mirror.";
            }
            if (err != null) { SetStatus(err, true); return false; }
            if (c != null) { _chain = c; Remirror(); }
            else _verts = r;
            _stretch = s;
            _drag = -1;
            if (_statusErr) SetStatus("", false);
            MarkDirty(stretching: true);
            return true;
        }

        private void Remirror() => _verts = SectionSymmetry.Full(_chain, _mirrorLR, _mirrorTB, _mapM, _mapF);

        // Turning a mirror on cuts the section at its line and replaces the far side with the near side's image
        // (Revert brings it back); turning both off leaves the polygon as it is.
        internal void SetMirror(bool lr, bool tb)
        {
            if (lr == _mirrorLR && tb == _mirrorTB) return;
            _drag = -1;
            if (!lr && !tb)
            {
                _mirrorLR = _mirrorTB = false;
                _chain = null;
                SpineSettings.SetMirror(false, false);
                return;
            }
            List<Vector2> c = SectionSymmetry.Chain(_verts, lr, tb, SectionSymmetry.MaxChain(lr, tb, ProceduralShapeSpine.MaxSectionVerts));
            if (c == null)
            {
                SetStatus("To mirror it, the section has to reach across the mirror line.", true);
                return;
            }
            _mirrorLR = lr;
            _mirrorTB = tb;
            _chain = c;
            SpineSettings.SetMirror(lr, tb);
            List<Vector2> before = _verts;
            Remirror();
            if (!SamePolygon(before, _verts)) MarkDirty();
            else { _stretch = 0f; _stretchBase = null; }   // the same shape: a stretch starts again from it
        }

        // The mirrors last ticked (SpineSettings) come back on for each section opened that they leave as it is:
        // both, else either one. A section they would change opens unmirrored (opening it isn't an edit, and Revert
        // still undoes a mirror); ticking the box then mirrors it.
        private bool ApplySavedMirror()
        {
            bool lr = SpineSettings.MirrorLR, tb = SpineSettings.MirrorTB;
            foreach ((bool l, bool t) in new[] { (lr, tb), (lr, false), (false, tb) })
            {
                if (!l && !t) continue;
                List<Vector2> c = SectionSymmetry.Chain(_verts, l, t, SectionSymmetry.MaxChain(l, t, ProceduralShapeSpine.MaxSectionVerts));
                if (c == null) continue;
                List<Vector2> full = SectionSymmetry.Full(c, l, t, _mapM, _mapF);
                if (!SamePolygon(full, _verts)) continue;
                _mirrorLR = l;
                _mirrorTB = t;
                _chain = c;
                _verts = full;
                return true;
            }
            return false;
        }

        // The same shape: the same corners in the same cyclic order (from any start), within a hair. Points along a
        // straight edge don't count (mirroring a symmetric section adds them where an edge crosses the line).
        private static bool SamePolygon(List<Vector2> a, List<Vector2> b)
        {
            a = Corners(a);
            b = Corners(b);
            int n = a.Count;
            if (n != b.Count) return false;
            for (int k = 0; k < n; k++)
            {
                int i = 0;
                while (i < n && (a[(i + k) % n] - b[i]).sqrMagnitude < 1e-8f) i++;
                if (i == n) return true;
            }
            return false;
        }

        private static List<Vector2> Corners(List<Vector2> v)
        {
            var o = new List<Vector2>(v.Count);
            int n = v.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 d1 = v[i] - v[(i + n - 1) % n], d2 = v[(i + 1) % n] - v[i];
                bool straight = Mathf.Abs(d1.x * d2.y - d1.y * d2.x) < 1e-5f * d1.magnitude * d2.magnitude && Vector2.Dot(d1, d2) > 0f;
                if (!straight) o.Add(v[i]);
            }
            return o;
        }

        // Vertex edits; with a mirror on they edit the master point (a mirrored vertex's own) and every image follows.
        internal void MoveVertex(int i, Vector2 p)
        {
            if (Mirroring)
            {
                int m = _mapM[i];
                Vector2 q = SectionSymmetry.Constrain(SectionSymmetry.Flip(p, _mapF[i]), m, _chain.Count - 1, _mirrorLR, _mirrorTB);
                if (q == _chain[m]) return;
                _chain[m] = q;
                Remirror();
            }
            else
            {
                if (p == _verts[i]) return;
                _verts[i] = p;
            }
            MarkDirty();
        }

        internal bool InsertOnEdge(int i, Vector2 p)
        {
            if (Mirroring)
            {
                if (_chain.Count >= SectionSymmetry.MaxChain(_mirrorLR, _mirrorTB, ProceduralShapeSpine.MaxSectionVerts)) return false;
                int j = (i + 1) % _verts.Count, n = _chain.Count - 1;
                int ma = _mapM[i], mb = _mapM[j];
                if (Mathf.Abs(ma - mb) != 1) return false;
                // an end point (on a mirror line) belongs to both images: the edge's other end says which
                int f = ma == 0 || ma == n ? _mapF[j] : _mapF[i];
                int at = Mathf.Max(ma, mb);
                _chain.Insert(at, SectionSymmetry.Constrain(SectionSymmetry.Flip(p, f), at, n + 1, _mirrorLR, _mirrorTB));
                Remirror();
            }
            else
            {
                if (_verts.Count >= ProceduralShapeSpine.MaxSectionVerts) return false;
                _verts.Insert(i + 1, p);
            }
            MarkDirty();
            return true;
        }

        internal bool DeleteVertex(int i)
        {
            if (Mirroring)
            {
                if (_chain.Count <= SectionSymmetry.MinChain(_mirrorLR, _mirrorTB)) return false;
                _chain.RemoveAt(_mapM[i]);
                int n = _chain.Count - 1;   // a new end goes onto its mirror line
                _chain[0] = SectionSymmetry.Constrain(_chain[0], 0, n, _mirrorLR, _mirrorTB);
                _chain[n] = SectionSymmetry.Constrain(_chain[n], n, n, _mirrorLR, _mirrorTB);
                Remirror();
            }
            else
            {
                if (_verts.Count <= 3) return false;
                _verts.RemoveAt(i);
            }
            MarkDirty();
            return true;
        }

        private void Select(string name)
            => Select(CrossSectionLibrary.Resolve(name), false);

        private void Select(CrossSection cs, bool craft)
        {
            _cs = cs;
            _craft = craft && !cs.IsBuiltIn;
            _current = cs.name;
            _verts = cs.EditableVerts();
            _mirrorLR = _mirrorTB = false;
            _chain = null;
            _dirty = false;
            _drag = -1;
            _confirm = null;
            _stretch = 0f;
            _stretchBase = null;
            _saveAsName = cs.IsBuiltIn ? cs.name + " custom" : cs.name;
            SetStatus(cs.IsBuiltIn ? "Built-in: edit, then Save As a new name."
                      : _craft ? "This craft's own section: Save updates the craft, Save As adds it to your shared sections." : "", false);
            if (!ApplySavedMirror() && (SpineSettings.MirrorLR || SpineSettings.MirrorTB))
                SetStatus((_status.Length > 0 ? _status + " " : "") + "Mirror off: this section isn't symmetric (tick it to make it so).", false);
        }

        private void SetStatus(string s, bool err) { _status = s; _statusErr = err; }

        private const float DropHeight = 440f;
        private List<(CrossSection, bool)> _dropList;

        // The dropdown's entries for the ticked sources: built-ins, the craft's own sections, the shared ones.
        private static List<(CrossSection, bool)> DropList()
        {
            var o = new List<(CrossSection, bool)>();
            IList<CrossSection> lib = CrossSectionLibrary.All;
            if (_showBuiltIn) foreach (CrossSection s in lib) if (s.IsBuiltIn) o.Add((s, false));
            if (_showCraft) foreach (CrossSection s in ProceduralShapeSpine.CraftSections()) o.Add((s, true));
            if (_showShared) foreach (CrossSection s in lib) if (!s.IsBuiltIn) o.Add((s, false));
            return o;
        }

        private void Update()
        {
            if (!HighLogic.LoadedSceneIsEditor) { Destroy(gameObject); return; }
            // Typing a name must not reach the editor's hotkeys, wherever the mouse is.
            bool want = _mouseOver || _drag >= 0 || _typing || _resizing || _panning;
            if (want && !_locked)
            {
                InputLockManager.SetControlLock(ControlTypes.EDITOR_LOCK | ControlTypes.CAMERACONTROLS | ControlTypes.KEYBOARDINPUT, LockId);
                _locked = true;
            }
            else if (!want && _locked) { InputLockManager.RemoveControlLock(LockId); _locked = false; }
        }

        private void OnDestroy()
        {
            if (_locked) InputLockManager.RemoveControlLock(LockId);
            if (_tex != null) Destroy(_tex);
            if (_instance == this) _instance = null;
        }

        private void OnGUI()
        {
            GUI.skin = HighLogic.Skin;
            // A click anywhere else ends typing; IMGUI would otherwise keep the field focused (and the
            // keyboard locked) after the user clicks into the scene.
            if (_typing && Event.current.type == EventType.MouseDown && !_win.Contains(Event.current.mousePosition))
            {
                GUIUtility.keyboardControl = 0;
                _typing = false;
            }
            // The window style draws no background: DrawFrame paints it around the plot, so the plot alone can be
            // see-through.
            if (_frameStyle == null)
            {
                _frameStyle = new GUIStyle(HighLogic.Skin.window);
                foreach (GUIStyleState st in new[] { _frameStyle.normal, _frameStyle.onNormal, _frameStyle.hover, _frameStyle.onHover,
                                                     _frameStyle.active, _frameStyle.onActive, _frameStyle.focused, _frameStyle.onFocused })
                    st.background = null;
            }
            // GUILayout.Window grows to fit but never shrinks: after the grid shrinks, one layout pass from zero size.
            Rect r = _win;
            if (_refit && Event.current.type == EventType.Layout) { r.width = 0f; r.height = 0f; _refit = false; }
            // The title is passed (it names the window to anything looking it up) although DrawFrame paints it again
            // over the background it draws.
            _win = GUILayout.Window(_winId, r, DrawWindow, Title, _frameStyle, GUILayout.Width(Mathf.Max(440f, _gridW + 24f)));
            DropDown();
            _tips.Draw(!_dropOpen && _drag < 0 && !_resizing);
            if (Event.current.type == EventType.Repaint || Event.current.isMouse)
                _mouseOver = _win.Contains(Event.current.mousePosition) || (_dropOpen && _dropRect.Contains(Event.current.mousePosition));
        }

        // The section list: a window of its own under the Section button, over the dialog (which keeps its size),
        // closed by a pick or a click anywhere else.
        private readonly int _dropId = "SpineCrossSectionDropDown".GetHashCode();
        private Rect _dropBtn;    // the Section button at the last repaint (dialog coordinates)
        private Rect _dropRect;   // the list (screen coordinates)

        private void DropDown()
        {
            if (!_dropOpen) return;
            _dropRect = new Rect(_win.x + _dropBtn.x, _win.y + _dropBtn.yMax + 2f, Mathf.Max(_dropBtn.width, 340f), DropHeight + 44f);
            _dropRect.y = Mathf.Max(0f, Mathf.Min(_dropRect.y, Screen.height - _dropRect.height));   // on screen
            Event e = Event.current;
            var button = new Rect(_win.x + _dropBtn.x, _win.y + _dropBtn.y, _dropBtn.width, _dropBtn.height);
            if (e.type == EventType.MouseDown && !_dropRect.Contains(e.mousePosition) && !button.Contains(e.mousePosition))
            {
                _dropOpen = false;
                return;
            }
            GUI.Window(_dropId, _dropRect, DrawDropDown, GUIContent.none, HighLogic.Skin.window);
            GUI.BringWindowToFront(_dropId);
        }

        private void DrawDropDown(int id)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Show sections from:", GUILayout.Width(130f));
            _showBuiltIn = Check(_showBuiltIn, "Built-in", 80f);
            _showShared = Check(_showShared, "Shared", 72f);
            _showCraft = Check(_showCraft, "Craft", 64f);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            // the list is fixed for the frame at Layout (IMGUI wants the same controls through Repaint)
            if (Event.current.type == EventType.Layout || _dropList == null) _dropList = DropList();
            _dropScroll = GUILayout.BeginScrollView(_dropScroll, GUILayout.Height(DropHeight));
            foreach ((CrossSection s, bool craft) in _dropList)
            {
                if (GUILayout.Button(s.name + (s.IsBuiltIn ? "  (built-in)" : craft ? "  (craft)" : "")))
                {
                    Select(s, craft);   // discards unsaved edits
                    _dropOpen = false;
                }
            }
            if (_dropList.Count == 0) GUILayout.Label("(nothing: tick a source above)");
            GUILayout.EndScrollView();
        }

        // A checkbox with its label beside it (SpineGui.Check).
        private static bool Check(bool on, string text, float width) => SpineGui.Check(on, text);

        private const string Title = "Spine Cross Sections";
        private GUIStyle _frameStyle;
        private bool _refit;
        private Rect _hole;   // the plot's rect at the last repaint (window coordinates)

        // The skin's window background everywhere but the plot (drawn in clipped pieces around it), then the title.
        private void DrawFrame()
        {
            var full = new Rect(0f, 0f, _win.width, _win.height);
            GUIStyle bg = HighLogic.Skin.window;
            if (_bgAlpha >= 1f || _hole.width <= 0f) bg.Draw(full, false, false, false, false);
            else
            {
                Rect h = _hole;
                Rect[] pieces =
                {
                    new Rect(0f, 0f, full.width, h.yMin),
                    new Rect(0f, h.yMax, full.width, full.height - h.yMax),
                    new Rect(0f, h.yMin, h.xMin, h.height),
                    new Rect(h.xMax, h.yMin, full.width - h.xMax, h.height),
                };
                foreach (Rect p in pieces)
                {
                    if (p.width <= 0f || p.height <= 0f) continue;
                    GUI.BeginGroup(p);
                    bg.Draw(new Rect(-p.x, -p.y, full.width, full.height), false, false, false, false);
                    GUI.EndGroup();
                }
            }
            _frameStyle.Draw(full, new GUIContent(Title), false, false, false, false);
        }

        // Tooltips, shown once the pointer rests on a control (SpineTips).
        private readonly SpineTips _tips = new SpineTips(Title);
        private void Tip(string text) => _tips.Add(text, _win.position);

        private void DrawWindow(int id)
        {
            _tips.BeginRepaint();
            if (Event.current.type == EventType.Repaint) DrawFrame();
            bool builtIn = _cs == null || _cs.IsBuiltIn;

            GUILayout.BeginHorizontal();
            GUILayout.Label("Section:", GUILayout.Width(60f));
            string label = _current + (builtIn ? "  (built-in)" : _craft ? "  (craft)" : "") + (_dirty ? "  *" : "") + "   ▾";
            if (GUILayout.Button(label)) _dropOpen = !_dropOpen;
            if (Event.current.type == EventType.Repaint) _dropBtn = GUILayoutUtility.GetLastRect();
            Tip("The section to edit: a built-in, one of your shared sections, or this craft's own");
            GUILayout.EndHorizontal();

            _gridRect = GUILayoutUtility.GetRect(_gridW, _gridH, GUILayout.ExpandWidth(false), GUILayout.ExpandHeight(false));
            if (Event.current.type == EventType.Repaint) _hole = _gridRect;
            HandleGridInput();
            if (Event.current.type == EventType.Repaint) DrawGrid();
            _tips.Add(_gridRect, "Drag a vertex to move it. Double-click an edge to add a vertex; right-click one to remove it. " +
                                 "Mouse wheel zooms; drag where there's no vertex (or with the middle button) to pan. " +
                                 "The box is the node's width x height.", _win.position);

            GUILayout.BeginHorizontal();
            _snap = Check(_snap, "Snap to grid", 120f);
            Tip("Dragged vertices land on the grid");
            GUILayout.Label($"{_verts.Count}/{ProceduralShapeSpine.MaxSectionVerts} vertices");
            Tip($"A section has up to {ProceduralShapeSpine.MaxSectionVerts} vertices");
            GUILayout.FlexibleSpace();
            GUILayout.Label("Grid");
            if (GUILayout.Button("-", GUILayout.Width(26f))) _gridIdx = Mathf.Max(0, _gridIdx - 1);
            Tip("A finer grid");
            GUILayout.Label(GridSteps[_gridIdx].ToString("0.####"), GUILayout.Width(48f));
            Tip("The grid step, as a share of the box");
            if (GUILayout.Button("+", GUILayout.Width(26f))) _gridIdx = Mathf.Min(GridSteps.Length - 1, _gridIdx + 1);
            Tip("A coarser grid");
            if (GUILayout.Button(_zoom == 1f && _center == Vector2.zero ? "1:1" : $"x{_zoom:0.#}", GUILayout.Width(52f)))
            {
                _zoom = 1f;
                _center = Vector2.zero;
            }
            Tip("The plot's zoom (mouse wheel; drag to pan): click for the whole box again");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Mirror:", GUILayout.Width(52f));
            bool lr = Check(_mirrorLR, "Left to right", 120f);
            Tip("Edit one side and the other follows. Turning it on replaces the far side (Revert undoes). It stays on for every left-right symmetric section you open.");
            bool tb = Check(_mirrorTB, "Top to bottom", 130f);
            Tip("Edit the top and the bottom follows. Turning it on replaces the bottom (Revert undoes). It stays on for every top-bottom symmetric section you open.");
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            if (lr != _mirrorLR || tb != _mirrorTB) SetMirror(lr, tb);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Stretch", GUILayout.Width(52f));
            float st = Mathf.Round(GUILayout.HorizontalSlider(_stretch, -1f, 1f, GUILayout.ExpandWidth(true)) * 20f) / 20f;
            Tip("Pulls the section's halves apart with straight runs between, fitted back in the box: right for a flat top and bottom, left for flat sides");
            GUILayout.Label(_stretch == 0f ? "0" : _stretch.ToString("+0.00;-0.00") + (_stretch > 0f ? " flat top" : " flat sides"), GUILayout.Width(110f));
            if (GUILayout.Button("0", GUILayout.Width(26f))) st = 0f;
            Tip("No stretch");
            GUILayout.EndHorizontal();
            if (st != _stretch) SetStretch(st);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Plot opacity", GUILayout.Width(90f));
            _bgAlpha = GUILayout.HorizontalSlider(_bgAlpha, 0f, 1f, GUILayout.ExpandWidth(true));
            Tip("Turn it down to see the scene through the plot, to trace a part's cross-section");
            GUILayout.Label(Mathf.RoundToInt(_bgAlpha * 100f) + "%", GUILayout.Width(40f));
            if (GUILayout.Button("Square", GUILayout.Width(64f))) { _gridW = _gridH = Mathf.Min(_gridW, _gridH); _refit = true; }
            Tip("Make the plot square (drag the window's corner to size it)");
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUI.enabled = !builtIn && _dirty;
            if (GUILayout.Button(_craft ? "Save to craft" : "Save"))
            {
                if (_craft) SaveToCraft();
                else SaveTo(_current, overwriteOk: true);
            }
            Tip(builtIn ? "Built-ins can't be overwritten: Save As a new name" : _craft ? "Update this craft's own copy of the section" : "Save over this section: every node using it follows");
            GUI.enabled = _dirty;
            if (GUILayout.Button("Revert")) Select(_cs, _craft);
            Tip("Undo the unsaved edits");
            GUI.enabled = !builtIn && !_craft;   // a craft's own section goes when no node uses it
            if (GUILayout.Button(_confirm == "Delete" ? "Really delete?" : "Delete"))
            {
                if (_confirm == "Delete")
                {
                    CrossSectionLibrary.Delete(_current);
                    string gone = _current;
                    Select(nameof(SpineProfile.Ellipse));
                    SetStatus($"Deleted \"{gone}\". Nodes still using it show as Ellipse.", false);
                }
                else { _confirm = "Delete"; SetStatus("Click again to delete.", false); }
            }
            Tip("Delete this shared section (click twice). Nodes using it show as Ellipse.");
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("Save as:", GUILayout.Width(60f));
            GUI.SetNextControlName(SaveAsControl);
            _saveAsName = GUILayout.TextField(_saveAsName ?? "");
            if (Event.current.type == EventType.Repaint) _typing = GUI.GetNameOfFocusedControl() == SaveAsControl;
            if (GUILayout.Button("Save As", GUILayout.Width(80f))) SaveTo(_saveAsName, overwriteOk: false);
            Tip("Save under a new name: it joins your shared sections, offered on every craft");
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_status))
            {
                Color c = GUI.contentColor;
                if (_statusErr) GUI.contentColor = new Color(1f, 0.5f, 0.4f);
                GUILayout.Label(_status);
                GUI.contentColor = c;
            }

            GUILayout.BeginHorizontal();   // Close stays clear of the corner grip
            if (GUILayout.Button("Close", GUILayout.Width(120f))) Destroy(gameObject);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            HandleResizeGrip();
            _tips.Add(new Rect(_win.width - 18f, _win.height - 18f, 16f, 16f), "Drag to size the plot", _win.position);
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 24f));
        }

        // Bottom-right corner grip: dragging it resizes the grid (and the window around it) in x and y.
        private void HandleResizeGrip()
        {
            const float size = 16f;
            var grip = new Rect(_win.width - size - 2f, _win.height - size - 2f, size, size);
            int ctl = GUIUtility.GetControlID(FocusType.Passive, grip);
            Event e = Event.current;
            switch (e.GetTypeForControl(ctl))
            {
                case EventType.MouseDown:
                    if (e.button != 0 || !grip.Contains(e.mousePosition)) break;
                    GUIUtility.hotControl = ctl;
                    _resizing = true;
                    e.Use();
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != ctl) break;
                    _gridW = Mathf.Clamp(_gridW + e.delta.x, MinGridPx, MaxGridPx);
                    _gridH = Mathf.Clamp(_gridH + e.delta.y, MinGridPx, MaxGridPx);
                    _refit = true;
                    e.Use();
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl != ctl) break;
                    GUIUtility.hotControl = 0;
                    _resizing = false;
                    e.Use();
                    break;
                case EventType.Repaint:
                    var col = new Color(1f, 1f, 1f, _resizing || grip.Contains(e.mousePosition) ? 0.9f : 0.45f);
                    for (int i = 0; i < 3; i++)   // three diagonal rows of dots, a corner grip
                        for (int j = 0; j <= i; j++)
                            GUI.DrawTexture(new Rect(grip.xMax - 4f - 5f * j, grip.yMax - 4f - 5f * (i - j), 2.5f, 2.5f),
                                            Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, col, 0f, 0f);
                    break;
            }
        }

        private void SaveTo(string name, bool overwriteOk)
        {
            name = name?.Trim();
            string nameErr = CrossSectionLibrary.ValidateName(name);
            if (nameErr != null) { SetStatus(nameErr, true); return; }
            string geomErr = SectionGeometry.Validate(_verts);
            if (geomErr != null) { SetStatus(geomErr, true); return; }
            if (!overwriteOk && (name != _current || _craft) && CrossSectionLibrary.Get(name) != null && _confirm != "Overwrite:" + name)
            {
                _confirm = "Overwrite:" + name;
                SetStatus($"Your shared sections have a \"{name}\". Click Save As again to overwrite it.", false);
                return;
            }
            CrossSectionLibrary.Save(name, SectionGeometry.Normalize(_verts));
            // the craft's own copies of that name give way to the shared one (Save As is how a craft's section is
            // brought into the shared list)
            bool fromCraft = false;
            foreach (ProceduralShapeSpine m in ProceduralShapeSpine.EditorSpines())
                if (m.nodes.Exists(n => n.pinned != null && n.pinned.name == name)) { m.ReplaceCraftSection(name, null); fromCraft = true; }
            Select(name);
            SetStatus($"Saved \"{name}\" to your shared sections (fitted to the box)." +
                      (fromCraft ? " This craft uses the shared one now." : " Pick it in a node's Section list."), false);
        }

        // A craft's own section edited: every node on the craft that has it takes the new shape.
        private void SaveToCraft()
        {
            string geomErr = SectionGeometry.Validate(_verts);
            if (geomErr != null) { SetStatus(geomErr, true); return; }
            CrossSection cs = CrossSection.Custom(_current, SectionGeometry.Normalize(_verts));
            foreach (ProceduralShapeSpine m in ProceduralShapeSpine.EditorSpines()) m.ReplaceCraftSection(_current, cs);
            Select(cs, true);
            SetStatus($"Saved \"{_current}\" on this craft (your shared sections are unchanged).", false);
        }

        // --- grid ---

        private float ScaleX => _gridRect.width / (2f * ViewHalf) * _zoom;
        private float ScaleY => _gridRect.height / (2f * ViewHalf) * _zoom;
        private float ViewHalfNow => ViewHalf / _zoom;   // the view's half-extent in unit space, either axis

        private Vector2 ToPx(Vector2 u) =>
            new Vector2(_gridRect.center.x + (u.x - _center.x) * ScaleX, _gridRect.center.y - (u.y - _center.y) * ScaleY);

        private Vector2 ToUnit(Vector2 px) =>
            new Vector2(_center.x + (px.x - _gridRect.center.x) / ScaleX, _center.y - (px.y - _gridRect.center.y) / ScaleY);

        // Zoom by `factor` keeping the unit point under the pointer where it is.
        private void ZoomAt(Vector2 px, float factor)
        {
            Vector2 u = ToUnit(px);
            _zoom = Mathf.Clamp(_zoom * factor, MinZoom, MaxZoom);
            _center = new Vector2(u.x - (px.x - _gridRect.center.x) / ScaleX, u.y + (px.y - _gridRect.center.y) / ScaleY);
        }

        private Vector2 Place(Vector2 u)
        {
            if (_snap)
            {
                float s = GridSteps[_gridIdx];
                u = new Vector2(Mathf.Round(u.x / s) * s, Mathf.Round(u.y / s) * s);
            }
            return new Vector2(Mathf.Clamp(u.x, -1f, 1f), Mathf.Clamp(u.y, -1f, 1f));
        }

        private int HitVertex(Vector2 px)
        {
            int best = -1;
            float bd = HitPx;
            for (int i = 0; i < _verts.Count; i++)
            {
                float d = Vector2.Distance(ToPx(_verts[i]), px);
                if (d <= bd) { bd = d; best = i; }
            }
            return best;
        }

        // Nearest edge within HitPx: the index of its first vertex, and where on it the mouse projects.
        private int HitEdge(Vector2 px, out Vector2 at)
        {
            int best = -1;
            float bd = HitPx;
            at = default;
            for (int i = 0; i < _verts.Count; i++)
            {
                Vector2 a = ToPx(_verts[i]), b = ToPx(_verts[(i + 1) % _verts.Count]);
                Vector2 ab = b - a;
                float t = ab.sqrMagnitude > 1e-6f ? Mathf.Clamp01(Vector2.Dot(px - a, ab) / ab.sqrMagnitude) : 0f;
                Vector2 q = a + t * ab;
                float d = Vector2.Distance(q, px);
                if (d <= bd) { bd = d; best = i; at = q; }
            }
            return best;
        }

        private void HandleGridInput()
        {
            int ctl = GUIUtility.GetControlID(FocusType.Passive, _gridRect);
            Event e = Event.current;
            switch (e.GetTypeForControl(ctl))
            {
                case EventType.ScrollWheel:
                    if (!_gridRect.Contains(e.mousePosition)) return;
                    ZoomAt(e.mousePosition, e.delta.y > 0f ? 1f / ZoomStep : ZoomStep);
                    e.Use();
                    break;

                case EventType.MouseDown:
                    if (!_gridRect.Contains(e.mousePosition)) return;
                    int v = HitVertex(e.mousePosition);
                    if (e.button == 0)
                    {
                        if (v >= 0) { _drag = v; GUIUtility.hotControl = ctl; }
                        else if (e.clickCount == 2)
                        {
                            int edge = HitEdge(e.mousePosition, out Vector2 at);
                            if (edge >= 0 && !InsertOnEdge(edge, Place(ToUnit(at))))
                                SetStatus($"At most {ProceduralShapeSpine.MaxSectionVerts} vertices.", true);
                        }
                        else { _panning = true; GUIUtility.hotControl = ctl; }   // no vertex under it: pan
                        e.Use();
                    }
                    else if (e.button == 1 && v >= 0)
                    {
                        if (!DeleteVertex(v)) SetStatus("A section needs at least 3 vertices.", true);
                        e.Use();
                    }
                    else if (e.button == 2) { _panning = true; GUIUtility.hotControl = ctl; e.Use(); }
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl != ctl) return;
                    if (_panning)
                    {
                        _center += new Vector2(-e.delta.x / ScaleX, e.delta.y / ScaleY);
                        e.Use();
                        return;
                    }
                    if (_drag < 0) return;
                    MoveVertex(_drag, Place(ToUnit(e.mousePosition)));
                    e.Use();
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl != ctl) return;
                    GUIUtility.hotControl = 0;
                    if (_panning) { _panning = false; e.Use(); return; }
                    _drag = -1;
                    string err = SectionGeometry.Validate(_verts);
                    if (err != null) SetStatus(err, true);
                    else if (_statusErr) SetStatus("", false);
                    e.Use();
                    break;
            }
        }

        private void MarkDirty(bool stretching = false)
        {
            _dirty = true;
            _confirm = null;
            if (stretching) return;
            _stretch = 0f;   // an edit: a stretch from here starts from the edited shape
            _stretchBase = null;
        }

        // Grid, box and outline are rasterized into a texture (redrawn only when they change): IMGUI
        // clips a rotated line's rect before rotating it, so rotated-quad lines vanish near the window
        // edge. Vertex handles are axis-aligned rects and are drawn live.
        private Texture2D _tex;
        private Color32[] _px;
        private string _texKey;
        private int _texW, _texH;

        private void DrawGrid()
        {
            bool valid = SectionGeometry.Validate(_verts) == null;
            Color edge = valid ? new Color(1f, 0.85f, 0.2f, 1f) : new Color(1f, 0.35f, 0.3f, 1f);
            int w = Mathf.RoundToInt(_gridRect.width), h = Mathf.RoundToInt(_gridRect.height);
            string key = _gridIdx + "|" + valid + "|" + w + "x" + h + "|" + Mathf.RoundToInt(_bgAlpha * 100f) + "|" + _mirrorLR + _mirrorTB
                         + "|" + _zoom.ToString("R") + "," + _center.x.ToString("R") + "," + _center.y.ToString("R")
                         + "|" + SectionGeometry.Format(_verts);
            if (_tex == null || key != _texKey)
            {
                RenderGrid(edge, w, h);
                _texKey = key;
            }
            GUI.DrawTexture(_gridRect, _tex);

            int hover = _drag >= 0 ? _drag : _gridRect.Contains(Event.current.mousePosition) ? HitVertex(Event.current.mousePosition) : -1;
            for (int i = 0; i < _verts.Count; i++)
            {
                Vector2 c = ToPx(_verts[i]);
                if (!_gridRect.Contains(c)) continue;   // zoomed or panned off the plot
                float r = (i == hover) ? 5f : 3.5f;
                Color col = (i == hover) ? Color.white : (i == 0 ? new Color(0.4f, 1f, 0.5f) : edge);
                if (i != hover && Mirroring && _mapF[i] != 0) col.a = 0.45f;   // a mirror image: dimmer
                GUI.DrawTexture(new Rect(c.x - r, c.y - r, 2f * r, 2f * r), Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, col, 0f, 0f);
            }
            if (hover >= 0)
            {
                Vector2 c = ToPx(_verts[hover]);
                GUI.Label(new Rect(c.x + 8f, c.y - 22f, 140f, 20f), SectionGeometry.Format(_verts[hover]));
            }
        }

        private void RenderGrid(Color edge, int w, int h)
        {
            w = Mathf.Max(1, w); h = Mathf.Max(1, h);
            if (_tex == null || _texW != w || _texH != h)
            {
                if (_tex != null) Destroy(_tex);
                _tex = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                _px = new Color32[w * h];
                _texW = w; _texH = h;
            }
            var bg = new Color32(20, 23, 28, (byte)Mathf.RoundToInt(255f * _bgAlpha));
            for (int i = 0; i < _px.Length; i++) _px[i] = bg;

            // fainter lines read on the dark fill; over the scene they need more weight
            float gridA = Mathf.Lerp(0.4f, 0.10f, _bgAlpha), axisA = Mathf.Lerp(0.6f, 0.28f, _bgAlpha);
            float step = GridSteps[_gridIdx];
            float hv = ViewHalfNow, x0 = _center.x - hv, x1 = _center.x + hv, y0 = _center.y - hv, y1 = _center.y + hv;
            if (step * Mathf.Min(TexScaleX, TexScaleY) >= 5f)
            {
                for (int k = Mathf.CeilToInt(x0 / step); k <= Mathf.FloorToInt(x1 / step); k++)
                    TexLine(new Vector2(k * step, y0), new Vector2(k * step, y1), new Color(1f, 1f, 1f, gridA), 1);
                for (int k = Mathf.CeilToInt(y0 / step); k <= Mathf.FloorToInt(y1 / step); k++)
                    TexLine(new Vector2(x0, k * step), new Vector2(x1, k * step), new Color(1f, 1f, 1f, gridA), 1);
            }
            // a mirror line drawn bolder and tinted
            var mirrorCol = new Color(1f, 0.45f, 0.9f, 0.85f);
            TexLine(new Vector2(0f, y0), new Vector2(0f, y1), _mirrorLR ? mirrorCol : new Color(1f, 1f, 1f, axisA), _mirrorLR ? 2 : 1);
            TexLine(new Vector2(x0, 0f), new Vector2(x1, 0f), _mirrorTB ? mirrorCol : new Color(1f, 1f, 1f, axisA), _mirrorTB ? 2 : 1);
            Vector2[] box = { new Vector2(-1f, -1f), new Vector2(1f, -1f), new Vector2(1f, 1f), new Vector2(-1f, 1f) };
            for (int i = 0; i < 4; i++) TexLine(box[i], box[(i + 1) % 4], new Color(0.4f, 0.8f, 1f, 0.6f), 1);
            for (int i = 0; i < _verts.Count; i++) TexLine(_verts[i], _verts[(i + 1) % _verts.Count], edge, 2);

            _tex.SetPixels32(_px);
            _tex.Apply(false);
        }

        private float TexScaleX => _texW / (2f * ViewHalf) * _zoom;
        private float TexScaleY => _texH / (2f * ViewHalf) * _zoom;

        // Unit-space segment into the texture (row 0 = bottom, so +y is up as in unit space), alpha-blended; cut to
        // the view first (zoomed in, the box's sides would run thousands of pixels off the texture).
        private void TexLine(Vector2 a, Vector2 b, Color col, int width)
        {
            if (!ClipToView(ref a, ref b)) return;
            var sc = new Vector2(TexScaleX, TexScaleY);
            var mid = new Vector2(0.5f * _texW, 0.5f * _texH);
            Vector2 pa = Vector2.Scale(a - _center, sc) + mid, pb = Vector2.Scale(b - _center, sc) + mid;
            int steps = Mathf.Max(1, Mathf.CeilToInt(Mathf.Max(Mathf.Abs(pb.x - pa.x), Mathf.Abs(pb.y - pa.y))));
            int lastX = int.MinValue, lastY = int.MinValue;
            for (int s = 0; s <= steps; s++)
            {
                Vector2 p = Vector2.Lerp(pa, pb, (float)s / steps);
                int x0 = Mathf.FloorToInt(p.x - 0.5f * (width - 1)), y0 = Mathf.FloorToInt(p.y - 0.5f * (width - 1));
                if (x0 == lastX && y0 == lastY) continue;
                lastX = x0; lastY = y0;
                for (int dy = 0; dy < width; dy++)
                    for (int dx = 0; dx < width; dx++) Blend(x0 + dx, y0 + dy, col);
            }
        }

        // The segment cut to the view (a little past it, for line width), Liang-Barsky; false if none of it is in view.
        private bool ClipToView(ref Vector2 a, ref Vector2 b)
        {
            float h = ViewHalfNow * 1.02f;
            float xmin = _center.x - h, xmax = _center.x + h, ymin = _center.y - h, ymax = _center.y + h;
            Vector2 d = b - a;
            float t0 = 0f, t1 = 1f;
            if (!ClipEdge(-d.x, a.x - xmin, ref t0, ref t1) || !ClipEdge(d.x, xmax - a.x, ref t0, ref t1) ||
                !ClipEdge(-d.y, a.y - ymin, ref t0, ref t1) || !ClipEdge(d.y, ymax - a.y, ref t0, ref t1))
                return false;
            Vector2 a0 = a;
            a = a0 + t0 * d;
            b = a0 + t1 * d;
            return true;
        }

        private static bool ClipEdge(float p, float q, ref float t0, ref float t1)
        {
            if (Mathf.Abs(p) < 1e-12f) return q >= 0f;
            float t = q / p;
            if (p < 0f) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
        }

        // "Over" compositing, so lines keep their own weight on a see-through background.
        private void Blend(int x, int y, Color col)
        {
            if (x < 0 || y < 0 || x >= _texW || y >= _texH) return;
            int i = y * _texW + x;
            Color d = _px[i];
            float a = col.a + d.a * (1f - col.a);
            if (a <= 0f) return;
            Color rgb = (col * col.a + d * (d.a * (1f - col.a))) / a;
            _px[i] = new Color(rgb.r, rgb.g, rgb.b, a);
        }
    }
}
