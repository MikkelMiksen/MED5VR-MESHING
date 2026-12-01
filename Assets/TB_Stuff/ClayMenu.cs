using UnityEngine;

/// <summary>
/// A floating button panel for carving, moving the clay, and undoing strokes.
/// Poke buttons with either index finger. Hold the Drag button to reposition the panel.
///
/// Setup: add this to the same GameObject as ClayCube (and ClayCubeMover). The references fill in
/// automatically. The panel builds itself from Unity primitives.
/// </summary>
public class ClayMenu : MonoBehaviour
{
    [Header("References (taken from ClayCube if left empty)")]
    public ClayCube clay;
    public ClayCubeMover mover;
    public OVRSkeleton leftSkeleton;
    public OVRSkeleton rightSkeleton;
    public Transform head;              // leave empty to use Camera.main

    [Header("Floating placement")]
    [Tooltip("Initial position in front of you, in head space (right, up, forward). Hold Drag to reposition.")]
    public Vector3 floatingPositionInHeadSpace = new Vector3(-0.25f, -0.3f, 0.5f);

    [Header("Look")]
    public Vector2 buttonSize = new Vector2(0.055f, 0.035f);
    public float gap = 0.006f;
    public float characterSize = 0.0025f;
    public int fontSize = 64;

    [Header("Poking")]
    [Tooltip("The fingertip must be this close to the button surface (meters) to press it.")]
    public float pressDepth = 0.012f;
    [Tooltip("Hover highlight starts at this distance, and the button re-arms beyond it.")]
    public float armDepth = 0.03f;
    [Tooltip("Only if the wrong finger presses the buttons: type the joint number of the finger you want. -1 = automatic (index fingertip).")]
    public int pokeBoneOverride = -1;

    enum Btn { Carve = 0, Move = 1, Undo = 2, Drag = 3 }
    const int ButtonCount = 4;

    Transform panel;
    readonly Vector2[] btnPos = new Vector2[ButtonCount];
    readonly Renderer[] btnRend = new Renderer[ButtonCount];
    readonly TextMesh[] btnText = new TextMesh[ButtonCount];
    readonly bool[] armed = new bool[ButtonCount];
    readonly bool[] hover = new bool[ButtonCount];
    readonly float[] flashUntil = new float[ButtonCount];
    readonly Color[] lastColor = new Color[ButtonCount];
    readonly string[] lastLabel = new string[ButtonCount];
    MaterialPropertyBlock mpb;

    bool floatingPlaced;
    bool loggedBones;
    bool dragging;
    OVRSkeleton dragSkeleton;
    Vector3 dragOffset;
    readonly Vector3[] tips = new Vector3[2];
    readonly OVRSkeleton[] tipHands = new OVRSkeleton[2];

    static readonly Color Idle = new Color(0.22f, 0.24f, 0.30f);
    static readonly Color Selected = new Color(0.20f, 0.65f, 0.35f);
    static readonly Color MoveOn = new Color(1.00f, 0.60f, 0.20f);
    static readonly Color Hover = new Color(0.40f, 0.50f, 0.85f);
    static readonly Color Flash = new Color(0.95f, 0.95f, 1.00f);
    static readonly Color Backing = new Color(0.07f, 0.07f, 0.09f);

    void Start()
    {
        if (clay == null) clay = GetComponent<ClayCube>();
        if (mover == null) mover = GetComponent<ClayCubeMover>();
        if (clay == null)
        {
            Debug.LogWarning("ClayMenu: assign the ClayCube.");
            enabled = false;
            return;
        }
        if (leftSkeleton == null) leftSkeleton = clay.leftSkeleton;
        if (rightSkeleton == null) rightSkeleton = clay.rightSkeleton;

        mpb = new MaterialPropertyBlock();
        BuildPanel();
    }

    void OnDestroy()
    {
        if (panel != null) Destroy(panel.gameObject);
    }

    // ------------------------------------------------------------------ build

    void BuildPanel()
    {
        Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");

        panel = new GameObject("ClayMenuPanel").transform;

        float w = 2f * buttonSize.x + 3f * gap;
        float hgt = 2f * buttonSize.y + 3f * gap;
        MakeCube("Backing", panel, new Vector3(0f, 0f, 0.004f), new Vector3(w, hgt, 0.004f), Backing);

        // Layout, seen from the viewer: top row Carve | Move, bottom row Undo | Drag
        float dx = buttonSize.x * 0.5f + gap * 0.5f;
        float dy = buttonSize.y * 0.5f + gap * 0.5f;
        btnPos[(int)Btn.Carve] = new Vector2(-dx, dy);
        btnPos[(int)Btn.Move] = new Vector2(dx, dy);
        btnPos[(int)Btn.Undo] = new Vector2(-dx, -dy);
        btnPos[(int)Btn.Drag] = new Vector2(dx, -dy);

        string[] labels = { "Carve", "Move: OFF", "Undo", "Drag" };
        for (int i = 0; i < ButtonCount; i++)
        {
            var root = new GameObject("Button " + (Btn)i).transform;
            root.SetParent(panel, false);
            root.localPosition = new Vector3(btnPos[i].x, btnPos[i].y, 0f);

            btnRend[i] = MakeCube("Face", root, Vector3.zero, new Vector3(buttonSize.x, buttonSize.y, 0.004f), Idle);

            var labelGo = new GameObject("Label");
            labelGo.transform.SetParent(root, false);
            labelGo.transform.localPosition = new Vector3(0f, 0f, -0.0035f);
            var tm = labelGo.AddComponent<TextMesh>();
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.characterSize = characterSize;
            tm.fontSize = fontSize;
            tm.color = Color.white;
            tm.text = labels[i];
            if (font != null)
            {
                tm.font = font;
                labelGo.GetComponent<MeshRenderer>().sharedMaterial = font.material;
            }
            btnText[i] = tm;
            lastLabel[i] = labels[i];
            lastColor[i] = new Color(-1f, -1f, -1f, -1f);
        }

    }

    Renderer MakeCube(string name, Transform parent, Vector3 localPos, Vector3 localScale, Color color)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        var col = go.GetComponent<Collider>();
        if (col != null) Destroy(col);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        go.transform.localScale = localScale;
        var r = go.GetComponent<Renderer>();
        SetColor(r, color);
        return r;
    }

    void SetColor(Renderer r, Color c)
    {
        r.GetPropertyBlock(mpb);
        mpb.SetColor("_BaseColor", c); // URP Lit
        mpb.SetColor("_Color", c);     // Built-in
        r.SetPropertyBlock(mpb);
    }

    // ----------------------------------------------------------------- update

    void LateUpdate()
    {
        if (panel == null) return;
        if (head == null && Camera.main != null) head = Camera.main.transform;
        if (head == null) return;

        LogBonesOnce();

        if (!floatingPlaced)
        {
            floatingPlaced = true;
            Vector3 flatFwd = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
            if (flatFwd.sqrMagnitude < 0.01f) flatFwd = Vector3.forward;
            Vector3 right = Vector3.Cross(Vector3.up, flatFwd);
            Vector3 pos = head.position + right * floatingPositionInHeadSpace.x
                                        + Vector3.up * floatingPositionInHeadSpace.y
                                        + flatFwd * floatingPositionInHeadSpace.z;
            panel.SetPositionAndRotation(pos, Quaternion.LookRotation(flatFwd, Vector3.up));
        }

        UpdatePoking();
        UpdateVisuals();
    }

    void LogBonesOnce()
    {
        if (loggedBones || rightSkeleton == null || !rightSkeleton.IsInitialized) return;
        loggedBones = true;
        bool xr = HandBoneIds.IsOpenXr(rightSkeleton);
        int id = pokeBoneOverride >= 0 ? pokeBoneOverride
                                       : HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xr);
        Debug.Log($"ClayMenu: poke hand skeleton has {rightSkeleton.Bones.Count} joints " +
                  $"({(xr ? "OpenXR" : "classic")} numbering), pressing with joint {id}");
    }

    bool TryGetIndexTip(OVRSkeleton s, out Vector3 tip)
    {
        tip = default;
        if (s == null || !s.IsInitialized || !s.IsDataValid) return false;

        bool xr = HandBoneIds.IsOpenXr(s);
        int target = pokeBoneOverride >= 0 ? pokeBoneOverride
                                           : HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xr);
        var bones = s.Bones;
        for (int i = 0; i < bones.Count; i++)
        {
            if ((int)bones[i].Id == target)
            {
                tip = bones[i].Transform.position;
                return true;
            }
        }
        return false;
    }

    void UpdatePoking()
    {
        int tipCount = 0;
        if (TryGetIndexTip(rightSkeleton, out Vector3 t0))
        {
            tips[tipCount] = t0;
            tipHands[tipCount++] = rightSkeleton;
        }
        if (TryGetIndexTip(leftSkeleton, out Vector3 t1))
        {
            tips[tipCount] = t1;
            tipHands[tipCount++] = leftSkeleton;
        }

        if (dragging)
        {
            if (dragSkeleton == null || !TryGetIndexTip(dragSkeleton, out Vector3 dragTip))
            {
                dragging = false;
                armed[(int)Btn.Drag] = true;
                return;
            }

            panel.position = dragTip + dragOffset;
            float depth = -panel.InverseTransformPoint(dragTip).z;
            if (depth < -0.02f || depth > armDepth)
            {
                dragging = false;
                dragSkeleton = null;
                armed[(int)Btn.Drag] = true;
                return;
            }

            System.Array.Clear(hover, 0, hover.Length);
            hover[(int)Btn.Drag] = true;
            return;
        }

        for (int b = 0; b < ButtonCount; b++)
        {
            bool hovering = false, inPress = false;
            int pressTip = -1;

            for (int k = 0; k < tipCount; k++)
            {
                Vector3 l = panel.InverseTransformPoint(tips[k]);
                float depth = -l.z;   // positive in front of the panel (the viewer's side)
                bool inside = Mathf.Abs(l.x - btnPos[b].x) < buttonSize.x * 0.5f &&
                              Mathf.Abs(l.y - btnPos[b].y) < buttonSize.y * 0.5f;
                if (!inside || depth < -0.02f) continue;

                if (depth < armDepth) hovering = true;
                if (depth <= pressDepth)
                {
                    inPress = true;
                    pressTip = k;
                }
            }

            if (!hovering) armed[b] = true;
            if (inPress && armed[b])
            {
                armed[b] = false;
                if ((Btn)b == Btn.Drag)
                {
                    dragging = true;
                    dragSkeleton = tipHands[pressTip];
                    dragOffset = panel.position - tips[pressTip];
                }
                else
                {
                    Press((Btn)b);
                }
                flashUntil[b] = Time.time + 0.15f;
            }
            hover[b] = hovering;
        }
    }

    void Press(Btn b)
    {
        switch (b)
        {
            case Btn.Carve:
                if (mover != null) mover.SetPlacementMode(false);
                else clay.sculptingEnabled = true;
                break;
            case Btn.Move:
                if (mover != null) mover.SetPlacementMode(!mover.placementMode);
                else clay.sculptingEnabled = !clay.sculptingEnabled;
                break;
            case Btn.Undo:  clay.Undo(); break;
            case Btn.Drag:  break;
        }
    }

    void UpdateVisuals()
    {
        bool moving = mover != null ? mover.placementMode : !clay.sculptingEnabled;

        for (int b = 0; b < ButtonCount; b++)
        {
            Color baseColor = Idle;
            if (b == (int)Btn.Carve && !moving) baseColor = Selected;
            else if (b == (int)Btn.Move && moving) baseColor = MoveOn;

            Color c = Time.time < flashUntil[b] ? Flash : (hover[b] ? Color.Lerp(baseColor, Hover, 0.6f) : baseColor);
            if (c != lastColor[b])
            {
                lastColor[b] = c;
                SetColor(btnRend[b], c);
            }
        }

        string moveLabel = moving ? "Move: ON" : "Move: OFF";
        if (moveLabel != lastLabel[(int)Btn.Move])
        {
            lastLabel[(int)Btn.Move] = moveLabel;
            btnText[(int)Btn.Move].text = moveLabel;
        }
    }
}