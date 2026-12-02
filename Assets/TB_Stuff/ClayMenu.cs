using UnityEngine;

/// <summary>
/// A floating button panel for the clay: "Move cube" (placement mode on/off) and "Undo".
///
/// The panel hangs in the room in front of you when the app starts and always turns to face you.
/// Poke a button with an index fingertip to press it.
/// To put the panel somewhere else: pinch (thumb + index) the handle bar along its top edge, drag, and
/// let go. Either hand works. (If you also use Move cube, keep the panel away from the clay, because a
/// pinch near the clay moves the clay.)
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

    [Header("Placement")]
    [Tooltip("Where the panel appears at start, in head space: right, up, forward (meters).")]
    public Vector3 startPositionInHeadSpace = new Vector3(-0.25f, -0.15f, 0.50f);
    [Tooltip("Keep the panel turned towards you. It only turns left/right, so it always stays upright.")]
    public bool faceYou = true;
    public float faceSmoothing = 10f;
    [Tooltip("How far (meters) outside the handle bar a pinch still grabs it.")]
    public float grabMargin = 0.03f;

    [Header("Look")]
    public Vector2 buttonSize = new Vector2(0.08f, 0.05f);
    public float handleHeight = 0.025f;
    public float gap = 0.006f;
    public float characterSize = 0.003f;
    public int fontSize = 64;

    [Header("Poking")]
    [Tooltip("The fingertip must be this close to the button surface (meters) to press it.")]
    public float pressDepth = 0.012f;
    [Tooltip("Hover highlight starts at this distance, and the button re-arms beyond it.")]
    public float armDepth = 0.03f;
    [Tooltip("Only if the wrong finger presses the buttons: type the joint number of the finger you want. -1 = automatic (index fingertip).")]
    public int pokeBoneOverride = -1;

    enum Btn { MoveCube = 0, Undo = 1, Shape = 2 }
    const int ButtonCount = 3;

    Transform panel;
    Renderer handleRend;
    float handleY;
    Vector2 handleSize;
    readonly Vector2[] btnPos = new Vector2[ButtonCount];
    readonly Renderer[] btnRend = new Renderer[ButtonCount];
    readonly TextMesh[] btnText = new TextMesh[ButtonCount];
    readonly bool[] armed = new bool[ButtonCount];
    readonly bool[] hover = new bool[ButtonCount];
    readonly float[] flashUntil = new float[ButtonCount];
    readonly Color[] lastColor = new Color[ButtonCount];
    readonly string[] lastLabel = new string[ButtonCount];
    Color lastHandleColor = new Color(-1f, -1f, -1f, -1f);
    MaterialPropertyBlock mpb;

    [Tooltip("Wait this long after start before placing, so headset tracking has settled (fixes spawning on the floor).")]
    public float placeDelay = 1.0f;

    bool placed;
    bool loggedBones;
    bool handleHover;
    readonly OVRHand[] ovrHands = new OVRHand[2];       // 0 = left, 1 = right
    readonly bool[] pinching = new bool[2];
    readonly bool[] wasPinching = new bool[2];
    readonly bool[] dragging = new bool[2];
    readonly Vector3[] pinchPoint = new Vector3[2];
    readonly Vector3[] dragOffset = new Vector3[2];
    readonly Vector3[] tips = new Vector3[2];

    static readonly Color Idle = new Color(0.22f, 0.24f, 0.30f);
    static readonly Color MoveOn = new Color(1.00f, 0.60f, 0.20f);
    static readonly Color Hover = new Color(0.40f, 0.50f, 0.85f);
    static readonly Color Flash = new Color(0.95f, 0.95f, 1.00f);
    static readonly Color Backing = new Color(0.07f, 0.07f, 0.09f);
    static readonly Color HandleIdle = new Color(0.35f, 0.35f, 0.42f);
    static readonly Color HandleDrag = new Color(1.00f, 0.60f, 0.20f);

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

        ovrHands[0] = leftSkeleton != null ? leftSkeleton.GetComponentInParent<OVRHand>() : null;
        ovrHands[1] = rightSkeleton != null ? rightSkeleton.GetComponentInParent<OVRHand>() : null;

        mpb = new MaterialPropertyBlock();
        BuildPanel();
    }

    void OnDestroy()
    {
        if (panel != null) Destroy(panel.gameObject);
    }

    /// <summary>Bring the panel back to its starting position in front of you.</summary>
    public void Recenter()
    {
        placed = false;
    }

    // ------------------------------------------------------------------ build

    void BuildPanel()
    {
        Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");

        panel = new GameObject("ClayMenuPanel").transform;

        float w = 3f * buttonSize.x + 4f * gap;
        float totalH = buttonSize.y + handleHeight + 3f * gap;
        MakeCube("Backing", panel, new Vector3(0f, 0f, 0.004f), new Vector3(w, totalH, 0.004f), Backing);

        // Handle bar along the top: pinch it and drag to move the whole panel.
        handleY = totalH * 0.5f - gap - handleHeight * 0.5f;
        handleSize = new Vector2(w - 2f * gap, handleHeight);
        handleRend = MakeCube("Handle", panel, new Vector3(0f, handleY, 0f),
                              new Vector3(handleSize.x, handleSize.y, 0.004f), HandleIdle);
        MakeLabel(font, panel, new Vector3(0f, handleY, -0.0035f), "pinch here and drag to move", characterSize * 0.6f);

        // Buttons underneath, seen from the viewer: Move cube | Undo
        float btnY = -totalH * 0.5f + gap + buttonSize.y * 0.5f;
        float dx = buttonSize.x + gap;
        btnPos[(int)Btn.MoveCube] = new Vector2(-dx, btnY);
        btnPos[(int)Btn.Undo] = new Vector2(0f, btnY);
        btnPos[(int)Btn.Shape] = new Vector2(dx, btnY);

        string[] labels = { "Move cube\nOFF", "Undo", "Shape\nBOX" };
        for (int i = 0; i < ButtonCount; i++)
        {
            var root = new GameObject("Button " + (Btn)i).transform;
            root.SetParent(panel, false);
            root.localPosition = new Vector3(btnPos[i].x, btnPos[i].y, 0f);

            btnRend[i] = MakeCube("Face", root, Vector3.zero, new Vector3(buttonSize.x, buttonSize.y, 0.004f), Idle);
            btnText[i] = MakeLabel(font, root, new Vector3(0f, 0f, -0.0035f), labels[i], characterSize);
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

    TextMesh MakeLabel(Font font, Transform parent, Vector3 localPos, string text, float size)
    {
        var go = new GameObject("Label");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        var tm = go.AddComponent<TextMesh>();
        tm.anchor = TextAnchor.MiddleCenter;
        tm.alignment = TextAlignment.Center;
        tm.characterSize = size;
        tm.fontSize = fontSize;
        tm.color = Color.white;
        tm.text = text;
        if (font != null)
        {
            tm.font = font;
            go.GetComponent<MeshRenderer>().sharedMaterial = font.material;
        }
        return tm;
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
        if (!placed)
        {
            if (Time.time < placeDelay || head.position.y < 0.3f) return;   // tracking not ready yet
            Place();
        }

        ReadPinches();
        UpdateDragging();
        if (faceYou) FaceHead(false);
        UpdatePoking();
        UpdateVisuals();
    }

    void Place()
    {
        placed = true;
        Vector3 flatFwd = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
        if (flatFwd.sqrMagnitude < 0.01f) flatFwd = Vector3.forward;
        Vector3 right = Vector3.Cross(Vector3.up, flatFwd);

        panel.position = head.position + right * startPositionInHeadSpace.x
                                       + Vector3.up * startPositionInHeadSpace.y
                                       + flatFwd * startPositionInHeadSpace.z;
        FaceHead(true);
        panel.gameObject.SetActive(true);
    }

    // The panel's forward axis points away from the viewer, so its text reads correctly from the front.
    void FaceHead(bool snap)
    {
        Vector3 away = panel.position - head.position;
        away.y = 0f;
        if (away.sqrMagnitude < 1e-4f) return;

        Quaternion target = Quaternion.LookRotation(away.normalized, Vector3.up);
        panel.rotation = snap ? target
                              : Quaternion.Slerp(panel.rotation, target, 1f - Mathf.Exp(-faceSmoothing * Time.deltaTime));
    }

    void LogBonesOnce()
    {
        if (loggedBones || rightSkeleton == null || !rightSkeleton.IsInitialized) return;
        loggedBones = true;
        bool xr = HandBoneIds.IsOpenXr(rightSkeleton);
        int id = pokeBoneOverride >= 0 ? pokeBoneOverride
                                       : HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xr);
        Debug.Log($"ClayMenu: hand skeleton has {rightSkeleton.Bones.Count} joints " +
                  $"({(xr ? "OpenXR" : "classic")} numbering), pressing with joint {id}");
    }

    // ---------------------------------------------------------------- pinching

    void ReadPinches()
    {
        for (int h = 0; h < 2; h++)
            pinching[h] = GetPinch(h, out pinchPoint[h]);
    }

    // Thumb + index pinch. Meta's own pinch state is used when available.
    bool GetPinch(int h, out Vector3 point)
    {
        point = default;
        OVRSkeleton s = h == 0 ? leftSkeleton : rightSkeleton;
        if (s == null || !s.IsInitialized || !s.IsDataValid) return false;

        bool xr = HandBoneIds.IsOpenXr(s);
        int idThumb = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_ThumbTip, xr);
        int idIndex = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xr);

        Transform thumb = null, index = null;
        var bones = s.Bones;
        for (int i = 0; i < bones.Count; i++)
        {
            int id = (int)bones[i].Id;
            if (id == idThumb) thumb = bones[i].Transform;
            else if (id == idIndex) index = bones[i].Transform;
        }
        if (thumb == null || index == null) return false;

        point = (thumb.position + index.position) * 0.5f;

        var ovr = ovrHands[h];
        if (ovr != null && ovr.IsTracked) return ovr.GetFingerIsPinching(OVRHand.HandFinger.Index);
        return Vector3.Distance(thumb.position, index.position) < 0.025f;
    }

    bool PointInHandle(Vector3 world)
    {
        Vector3 l = panel.InverseTransformPoint(world);
        return Mathf.Abs(l.x) < handleSize.x * 0.5f + grabMargin &&
               Mathf.Abs(l.y - handleY) < handleSize.y * 0.5f + grabMargin &&
               Mathf.Abs(l.z) < 0.06f;
    }

    void UpdateDragging()
    {
        handleHover = false;
        for (int h = 0; h < 2; h++)
        {
            bool rising = pinching[h] && !wasPinching[h];
            wasPinching[h] = pinching[h];

            if (!pinching[h])
            {
                dragging[h] = false;
                continue;
            }

            bool inHandle = PointInHandle(pinchPoint[h]);
            if (inHandle) handleHover = true;

            if (dragging[h])
            {
                panel.position = pinchPoint[h] + dragOffset[h];
            }
            else if (rising && inHandle && !dragging[0] && !dragging[1])
            {
                dragging[h] = true;
                dragOffset[h] = panel.position - pinchPoint[h];
            }
        }
    }

    // ----------------------------------------------------------------- poking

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
        // A hand that is pinching is not poking (it may be dragging the panel or moving the cube).
        int tipCount = 0;
        for (int h = 0; h < 2; h++)
        {
            if (pinching[h]) continue;
            if (TryGetIndexTip(h == 0 ? leftSkeleton : rightSkeleton, out Vector3 t)) tips[tipCount++] = t;
        }
        bool locked = dragging[0] || dragging[1];

        for (int b = 0; b < ButtonCount; b++)
        {
            if (locked)
            {
                hover[b] = false;
                armed[b] = false;
                continue;
            }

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
            case Btn.MoveCube:
                if (mover != null) mover.SetPlacementMode(!mover.placementMode);
                else clay.sculptingEnabled = !clay.sculptingEnabled;
                break;
            case Btn.Undo:
                clay.Undo();
                break;
            case Btn.Shape:
                clay.ToggleStartShape();
                break;
        }
    }

    void UpdateVisuals()
    {
        bool moving = mover != null ? mover.placementMode : !clay.sculptingEnabled;

        for (int b = 0; b < ButtonCount; b++)
        {
            Color baseColor = (b == (int)Btn.MoveCube && moving) ? MoveOn : Idle;
            Color c = Time.time < flashUntil[b] ? Flash : (hover[b] ? Color.Lerp(baseColor, Hover, 0.6f) : baseColor);
            if (c != lastColor[b])
            {
                lastColor[b] = c;
                SetColor(btnRend[b], c);
            }
        }

        string moveLabel = moving ? "Move cube\nON" : "Move cube\nOFF";
        if (moveLabel != lastLabel[(int)Btn.MoveCube])
        {
            lastLabel[(int)Btn.MoveCube] = moveLabel;
            btnText[(int)Btn.MoveCube].text = moveLabel;
        }

        string shapeLabel = clay.startShape == ClayStartShape.Sphere ? "Shape\nSPHERE" : "Shape\nBOX";
        if (shapeLabel != lastLabel[(int)Btn.Shape])
        {
            lastLabel[(int)Btn.Shape] = shapeLabel;
            btnText[(int)Btn.Shape].text = shapeLabel;
        }

        Color hc = (dragging[0] || dragging[1]) ? HandleDrag : (handleHover ? Hover : HandleIdle);
        if (hc != lastHandleColor)
        {
            lastHandleColor = hc;
            SetColor(handleRend, hc);
        }
    }
}