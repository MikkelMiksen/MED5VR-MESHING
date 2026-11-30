using UnityEngine;

/// <summary>
/// A small button panel for the clay: Carve, Add, Move (placement mode on/off) and Undo.
/// Buttons are pressed by poking them with an index fingertip, so no pinch gestures are needed.
///
/// By default the panel floats above the back of your LEFT wrist and appears only when your palm
/// faces away from you (like checking a watch). It hides when the palm turns towards you, and also
/// when that hand is close to the clay, so it does not pop up while you are shaping. The RIGHT index
/// finger presses the buttons.
///
/// Untick Attach To Wrist to put the panel in the room instead (placed once, in front of you, at
/// start). Then it is always visible and either index finger can press.
///
/// Setup: add this to the same GameObject as ClayCube (and ClayCubeMover). The references fill in
/// automatically. The panel builds itself from Unity primitives.
/// </summary>
public class ClayMenu : MonoBehaviour
{
    [Header("References (taken from ClayCube if left empty)")]
    public ClayCube clay;
    public ClayCubeMover mover;
    public OVRSkeleton wristSkeleton;   // the hand that wears the panel
    public OVRSkeleton pokeSkeleton;    // the hand that presses the buttons
    public Transform head;              // leave empty to use Camera.main

    [Header("Placement")]
    public bool attachToWrist = true;
    [Tooltip("Tick if the panel is on the left hand (it is by default). Untick for the right hand.")]
    public bool menuOnLeftHand = true;
    [Tooltip("How far above the back of the wrist the panel floats, in meters.")]
    public float heightAboveWrist = 0.05f;
    [Tooltip("How far up the forearm from the wrist the panel sits, in meters.")]
    public float distanceUpForearm = 0.07f;
    [Tooltip("Show the panel only when the palm faces away from you by at least this much (0 = sideways, 1 = straight away).")]
    [Range(0f, 1f)] public float palmAwayThreshold = 0.35f;
    [Tooltip("Hide the panel while the wrist hand is closer than this (meters) to the clay.")]
    public bool hideNearClay = true;
    public float hideNearClayDistance = 0.12f;
    [Tooltip("Room-fixed mode only: position in front of you at start, in head space (right, up, forward).")]
    public Vector3 floatingPositionInHeadSpace = new Vector3(-0.25f, -0.3f, 0.5f);
    public float followSmoothing = 20f;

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

    enum Btn { Carve = 0, Add = 1, Move = 2, Undo = 3 }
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

    bool visibleLast;
    bool floatingPlaced;
    bool loggedBones;
    readonly Vector3[] tips = new Vector3[2];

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
        if (wristSkeleton == null) wristSkeleton = clay.leftSkeleton;
        if (pokeSkeleton == null) pokeSkeleton = clay.rightSkeleton;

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

        // Layout, seen from the viewer: top row Carve | Add, bottom row Move | Undo
        float dx = buttonSize.x * 0.5f + gap * 0.5f;
        float dy = buttonSize.y * 0.5f + gap * 0.5f;
        btnPos[(int)Btn.Carve] = new Vector2(-dx, dy);
        btnPos[(int)Btn.Add]   = new Vector2(dx, dy);
        btnPos[(int)Btn.Move]  = new Vector2(-dx, -dy);
        btnPos[(int)Btn.Undo]  = new Vector2(dx, -dy);

        string[] labels = { "Carve", "Add", "Move: OFF", "Undo" };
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

        panel.gameObject.SetActive(false);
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

        bool visible;
        Vector3 pos = panel.position;
        Quaternion rot = panel.rotation;

        if (attachToWrist)
        {
            visible = TryGetWristPose(out Vector3 p, out Quaternion r);
            if (visible)
            {
                if (!visibleLast)
                {
                    pos = p;
                    rot = r;
                }
                else
                {
                    float k = 1f - Mathf.Exp(-followSmoothing * Time.deltaTime);
                    pos = Vector3.Lerp(pos, p, k);
                    rot = Quaternion.Slerp(rot, r, k);
                }
            }
        }
        else
        {
            visible = true;
            if (!floatingPlaced)
            {
                floatingPlaced = true;
                Vector3 flatFwd = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
                if (flatFwd.sqrMagnitude < 0.01f) flatFwd = Vector3.forward;
                Vector3 right = Vector3.Cross(Vector3.up, flatFwd);
                pos = head.position + right * floatingPositionInHeadSpace.x
                                    + Vector3.up * floatingPositionInHeadSpace.y
                                    + flatFwd * floatingPositionInHeadSpace.z;
                rot = Quaternion.LookRotation(flatFwd, Vector3.up);
            }
        }

        if (visible != panel.gameObject.activeSelf) panel.gameObject.SetActive(visible);
        if (!visible)
        {
            visibleLast = false;
            return;
        }
        visibleLast = true;
        panel.SetPositionAndRotation(pos, rot);

        UpdatePoking();
        UpdateVisuals();
    }

    void LogBonesOnce()
    {
        if (loggedBones || pokeSkeleton == null || !pokeSkeleton.IsInitialized) return;
        loggedBones = true;
        bool xr = HandBoneIds.IsOpenXr(pokeSkeleton);
        int id = pokeBoneOverride >= 0 ? pokeBoneOverride
                                       : HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xr);
        Debug.Log($"ClayMenu: poke hand skeleton has {pokeSkeleton.Bones.Count} joints " +
                  $"({(xr ? "OpenXR" : "classic")} numbering), pressing with joint {id}");
    }

    // Returns true when the panel should be visible. The panel sits above the back of the wrist, with
    // its text facing you and kept upright, and is only shown while the palm faces away from you.
    bool TryGetWristPose(out Vector3 pos, out Quaternion rot)
    {
        pos = default;
        rot = Quaternion.identity;

        var s = wristSkeleton;
        if (s == null || !s.IsInitialized || !s.IsDataValid) return false;

        bool xr = HandBoneIds.IsOpenXr(s);
        int idWrist = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_WristRoot, xr);
        int idIndex1 = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_Index1, xr);
        int idMiddle1 = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_Middle1, xr);
        int idPinky1 = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_Pinky1, xr);

        Transform wrist = null, index1 = null, pinky1 = null, middle1 = null;
        var bones = s.Bones;
        for (int i = 0; i < bones.Count; i++)
        {
            int id = (int)bones[i].Id;
            if (id == idWrist) wrist = bones[i].Transform;
            else if (id == idIndex1) index1 = bones[i].Transform;
            else if (id == idPinky1) pinky1 = bones[i].Transform;
            else if (id == idMiddle1) middle1 = bones[i].Transform;
        }
        if (wrist == null || index1 == null || pinky1 == null || middle1 == null) return false;

        Vector3 w = wrist.position;
        Vector3 fingers = (middle1.position - w).normalized;
        Vector3 across = index1.position - pinky1.position;        // from the pinky side to the thumb side
        Vector3 palm = Vector3.Cross(fingers, across).normalized;  // points out of the palm (right hand)
        if (menuOnLeftHand) palm = -palm;                          // mirrored for the left hand

        // +1 = palm towards your face, -1 = palm straight away from you. A little hysteresis stops flicker.
        float facing = Vector3.Dot(palm, (head.position - w).normalized);
        bool show = visibleLast ? facing < -0.1f : facing < -palmAwayThreshold;

        if (show && hideNearClay && clay != null)
        {
            float limit = hideNearClayDistance + (visibleLast ? 0f : 0.03f);
            if (DistanceToClay(w) < limit) show = false;
        }

        pos = w - palm * heightAboveWrist - fingers * distanceUpForearm;   // back-of-hand side, up the forearm

        Vector3 up = Vector3.ProjectOnPlane(Vector3.up, palm);
        if (up.sqrMagnitude < 0.05f) up = fingers;
        rot = Quaternion.LookRotation(palm, up.normalized);                // forward points away from the viewer
        return show;
    }

    float DistanceToClay(Vector3 world)
    {
        Transform t = clay.transform;
        Vector3 p = t.InverseTransformPoint(world);
        float half = clay.size * 0.5f + clay.padding;
        Vector3 q = new Vector3(Mathf.Abs(p.x) - half, Mathf.Abs(p.y) - half, Mathf.Abs(p.z) - half);
        Vector3 outside = new Vector3(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f), Mathf.Max(q.z, 0f));
        return outside.magnitude * t.lossyScale.x;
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
        if (TryGetIndexTip(pokeSkeleton, out Vector3 t0)) tips[tipCount++] = t0;
        if (!attachToWrist && TryGetIndexTip(wristSkeleton, out Vector3 t1)) tips[tipCount++] = t1;

        for (int b = 0; b < ButtonCount; b++)
        {
            bool hovering = false, inPress = false;

            for (int k = 0; k < tipCount; k++)
            {
                Vector3 l = panel.InverseTransformPoint(tips[k]);
                float depth = -l.z;   // positive in front of the panel (the viewer's side)
                bool inside = Mathf.Abs(l.x - btnPos[b].x) < buttonSize.x * 0.5f &&
                              Mathf.Abs(l.y - btnPos[b].y) < buttonSize.y * 0.5f;
                if (!inside || depth < -0.02f) continue;

                if (depth < armDepth) hovering = true;
                if (depth <= pressDepth) inPress = true;
            }

            if (!hovering) armed[b] = true;
            if (inPress && armed[b])
            {
                armed[b] = false;
                Press((Btn)b);
                flashUntil[b] = Time.time + 0.15f;
            }
            hover[b] = hovering;
        }
    }

    void Press(Btn b)
    {
        switch (b)
        {
            case Btn.Carve: clay.SetTool(ClayTool.Carve); break;
            case Btn.Add:   clay.SetTool(ClayTool.Add); break;
            case Btn.Move:
                if (mover != null) mover.SetPlacementMode(!mover.placementMode);
                else clay.sculptingEnabled = !clay.sculptingEnabled;
                break;
            case Btn.Undo:  clay.Undo(); break;
        }
    }

    void UpdateVisuals()
    {
        bool moving = mover != null ? mover.placementMode : !clay.sculptingEnabled;

        for (int b = 0; b < ButtonCount; b++)
        {
            Color baseColor = Idle;
            if (b == (int)Btn.Carve && clay.tool == ClayTool.Carve) baseColor = Selected;
            else if (b == (int)Btn.Add && clay.tool == ClayTool.Add) baseColor = Selected;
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