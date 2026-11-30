using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

public enum ClayTool { Carve, Add }
public enum ClayStartShape { Box, Sphere }

/// <summary>
/// Volume-based hand-sculpted clay for Meta Quest 3 (standalone, passthrough).
/// Requires: Meta XR Core SDK, OVRCameraRig with OVRSkeleton on both hands, Burst, Collections, Mathematics.
///
/// How it works
///  - The clay is a grid of signed-distance values (negative = inside clay). It starts as a box or sphere.
///  - CARVE tool: every finger segment and the palm remove clay where they overlap it. Press your hand
///    against the real object and the clay is cut away to the shape of your hand. A flat palm cuts flat faces.
///  - ADD tool: the fingertips add clay around themselves (like drawing with a ball of clay).
///  - Because it is a volume and not a stretched surface, clay can be removed or added anywhere, in any
///    direction, so shapes no longer collapse towards a ball and boxes stay boxy.
///  - The surface is rebuilt (surface nets) only in the chunks near your hands.
///
/// Gestures (left hand, held about 0.35 s, with the hand away from the clay):
///  - Thumb + ring finger:  undo last stroke
///  - Thumb + pinky:        switch tool between Carve and Add (red cursor dots = carve, green = add)
/// Left controller: X = undo, left thumbstick click = switch tool.
/// ClayCubeMover (placement mode, Y / left middle pinch) works unchanged with this script.
///
/// Tint: ClayCubeMover tints this object's own renderer; this script copies that tint to the chunk meshes.
/// </summary>
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
public class ClayCube : MonoBehaviour
{
    [Header("Volume")]
    public ClayStartShape startShape = ClayStartShape.Box;
    [Tooltip("Starting box edge length / sphere diameter in meters (before transform scale).")]
    public float size = 0.2f;
    [Tooltip("Empty space around the starting shape, so clay can be added outside it (meters).")]
    public float padding = 0.06f;
    [Tooltip("Voxel size in meters. 0.004 = 4 mm. Raise to 0.005-0.006 if it is slow on the headset.")]
    public float voxelSize = 0.004f;

    [Header("Hands")]
    public OVRSkeleton leftSkeleton;
    public OVRSkeleton rightSkeleton;

    [Header("Mode")]
    [Tooltip("When false, hands pass through the clay without touching it (used while placing the cube).")]
    public bool sculptingEnabled = true;

    [Header("Tool")]
    public ClayTool tool = ClayTool.Carve;
    [Tooltip("Radius (meters) of the clay ball added around each fingertip in Add mode.")]
    public float addRadius = 0.010f;
    [Tooltip("A fingertip only adds clay when it is within this distance (meters) of the existing surface, or inside the clay. Hovering further away does nothing.")]
    public float addTouchDistance = 0.008f;
    [Tooltip("Clay is only added to voxels within this distance (meters) of the existing surface, so it always grows from what is already there.")]
    public float addReach = 0.006f;
    [Tooltip("Pinch gestures for undo / switching tool. Off by default: use ClayMenu instead.")]
    public bool enableGestures = false;

    [Header("One object")]
    [Tooltip("After carving, any piece that is no longer connected to the main body is removed.")]
    public bool keepSingleObject = true;
    [Tooltip("Minimum seconds between cleanup checks while carving.")]
    public float cleanupInterval = 0.4f;

    [Header("Flatten (flat hand)")]
    [Tooltip("In Carve mode, a hand held flat with the fingers stretched out becomes a flat slab. Pressing it into the clay leaves a perfectly flat surface. The cursor dot on that hand turns blue.")]
    public bool autoFlatten = true;
    [Tooltip("How straight every finger must be to start flattening (1 = perfectly straight).")]
    [Range(0.5f, 1f)] public float flatStraightEnter = 0.93f;
    [Tooltip("Flattening stops when a finger bends below this (a bit lower than the start value, so it does not flicker).")]
    [Range(0.5f, 1f)] public float flatStraightExit = 0.88f;
    [Tooltip("Fingertips must be this close (meters) to the palm's plane to start flattening.")]
    public float flatPlaneEnter = 0.025f;
    public float flatPlaneExit = 0.04f;
    [Tooltip("Half the thickness (meters) of the flat slab. The flat face sits this far from the hand's joint plane.")]
    public float flatHalfThickness = 0.014f;
    [Tooltip("Extra length (meters) of the slab past the fingertips and behind the wrist.")]
    public float flatPadding = 0.01f;
    public float toolHoldTime = 0.35f;
    [Tooltip("Left-hand fingertip that pinches with the thumb to switch tool.")]
    public OVRSkeleton.BoneId toolFingerTip = OVRSkeleton.BoneId.Hand_PinkyTip;
    [Tooltip("Small dots on the index fingertips: red = carve, green = add.")]
    public bool showToolIndicators = true;

    [Header("Hand collision (meters)")]
    public float fingerRadius = 0.009f;
    public float palmRadius = 0.015f;
    [Tooltip("Max extra capsule samples per frame when the hand moves fast.")]
    public int maxSubSteps = 4;

    [Header("Cleanup")]
    [Tooltip("Smoothing passes applied to the touched area after each stroke. 0 = off (keeps edges crisp).")]
    public int smoothIterations = 1;
    [Range(0f, 1f)] public float smoothStrength = 0.25f;
    [Tooltip("Seconds without the hand near the clay before a stroke is considered finished.")]
    public float strokeEndDelay = 0.3f;

    [Header("Undo")]
    public int maxUndo = 12;
    public float undoHoldTime = 0.35f;
    [Tooltip("Left hand must be at least this far (meters) from the clay for a gesture to count.")]
    public float undoMinHandDistance = 0.12f;
    public float undoPinchOn = 0.020f;
    public float undoPinchOff = 0.035f;
    [Tooltip("Left-hand fingertip that pinches with the thumb to undo.")]
    public OVRSkeleton.BoneId undoFingerTip = OVRSkeleton.BoneId.Hand_RingTip;

    // ---- constants
    const int ChunkCells = 16;
    const int TruncVoxels = 4;

    // ---- hand model
    static readonly OVRSkeleton.BoneId[][] fingerChains =
    {
        new[] { OVRSkeleton.BoneId.Hand_Thumb1,  OVRSkeleton.BoneId.Hand_Thumb2,  OVRSkeleton.BoneId.Hand_Thumb3,  OVRSkeleton.BoneId.Hand_ThumbTip },
        new[] { OVRSkeleton.BoneId.Hand_Index1,  OVRSkeleton.BoneId.Hand_Index2,  OVRSkeleton.BoneId.Hand_Index3,  OVRSkeleton.BoneId.Hand_IndexTip },
        new[] { OVRSkeleton.BoneId.Hand_Middle1, OVRSkeleton.BoneId.Hand_Middle2, OVRSkeleton.BoneId.Hand_Middle3, OVRSkeleton.BoneId.Hand_MiddleTip },
        new[] { OVRSkeleton.BoneId.Hand_Ring1,   OVRSkeleton.BoneId.Hand_Ring2,   OVRSkeleton.BoneId.Hand_Ring3,   OVRSkeleton.BoneId.Hand_RingTip },
        new[] { OVRSkeleton.BoneId.Hand_Pinky1,  OVRSkeleton.BoneId.Hand_Pinky2,  OVRSkeleton.BoneId.Hand_Pinky3,  OVRSkeleton.BoneId.Hand_PinkyTip },
    };

    static readonly OVRSkeleton.BoneId[,] palmLinks =
    {
        { OVRSkeleton.BoneId.Hand_WristRoot, OVRSkeleton.BoneId.Hand_Thumb1 },
        { OVRSkeleton.BoneId.Hand_WristRoot, OVRSkeleton.BoneId.Hand_Index1 },
        { OVRSkeleton.BoneId.Hand_WristRoot, OVRSkeleton.BoneId.Hand_Middle1 },
        { OVRSkeleton.BoneId.Hand_WristRoot, OVRSkeleton.BoneId.Hand_Ring1 },
        { OVRSkeleton.BoneId.Hand_WristRoot, OVRSkeleton.BoneId.Hand_Pinky1 },
        { OVRSkeleton.BoneId.Hand_Index1,    OVRSkeleton.BoneId.Hand_Middle1 },
        { OVRSkeleton.BoneId.Hand_Middle1,   OVRSkeleton.BoneId.Hand_Ring1 },
        { OVRSkeleton.BoneId.Hand_Ring1,     OVRSkeleton.BoneId.Hand_Pinky1 },
    };

    static readonly OVRSkeleton.BoneId[] tipBones =
    {
        OVRSkeleton.BoneId.Hand_ThumbTip, OVRSkeleton.BoneId.Hand_IndexTip, OVRSkeleton.BoneId.Hand_MiddleTip,
        OVRSkeleton.BoneId.Hand_RingTip,  OVRSkeleton.BoneId.Hand_PinkyTip,
    };

    struct Capsule
    {
        public float3 a;
        public float3 b;
        public float r;
    }

    // An oriented box (used for a flat hand). ax/ay/az are unit axes, half = half-size along each.
    struct Slab
    {
        public float3 center;
        public float3 ax;
        public float3 ay;
        public float3 az;
        public float3 half;
    }

    struct Vertex
    {
        public float3 pos;
        public float3 nrm;
    }

    class HandState
    {
        public readonly Vector3[] prev = new Vector3[40];
        public readonly bool[] prevHave = new bool[40];
        public bool prevValid;
        public bool tracked;
        public Vector3 wrist;
        public Vector3 indexTip;
        public float thumbUndo = 1f;
        public float thumbTool = 1f;
        public bool flat;   // hand is held flat with the fingers stretched out
    }

    class HoldState
    {
        public float t;
        public bool fired;
    }

    static readonly VertexAttributeDescriptor[] Layout =
    {
        new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
        new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
    };
    const MeshUpdateFlags NoChecks = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;

    // ---- volume data
    int n, cells, chunksPerAxis;
    float h, trunc;
    float3 origin;
    NativeArray<float> sdf, tmp;
    NativeArray<Capsule> capsules;
    NativeArray<Slab> slabs;
    int slabCount;
    readonly int[] flatIds = new int[9];
    NativeArray<int> changed;
    NativeArray<int> labels, stack, islandResult;
    bool xrNumbering;   // does the hand skeleton use OpenXR joint numbers? (see HandBoneIds)
    bool needsCleanup;
    float nextCleanup;
    int capsuleCount;

    // ---- chunks
    NativeList<Vertex>[] chunkVerts;
    NativeList<int>[] chunkInds;
    bool[] chunkDirty;
    readonly List<int> pendingChunks = new List<int>();
    GameObject[] chunkGO;
    Mesh[] chunkMesh;
    MeshRenderer[] chunkRend;
    JobHandle handle;
    bool pending;

    // ---- stroke / undo
    bool inStroke, strokeChanged;
    float idleTime;
    NativeArray<float> strokeSnapshot;
    int3 strokeLo, strokeHi;
    readonly List<NativeArray<float>> undoStack = new List<NativeArray<float>>();
    readonly HoldState undoHold = new HoldState();
    readonly HoldState toolHold = new HoldState();

    // ---- per-frame scratch
    readonly HandState handL = new HandState();
    readonly HandState handR = new HandState();
    readonly Vector3[] bonePos = new Vector3[40];
    readonly bool[] boneHave = new bool[40];
    readonly Vector3[] localPos = new Vector3[40];

    // ---- tint sync + indicators
    MeshRenderer baseRenderer;
    MaterialPropertyBlock tintBlock;
    Color lastTint = new Color(-1f, -1f, -1f, -1f);
    bool haveTint;
    static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
    GameObject[] indicators;
    MaterialPropertyBlock indicatorBlock;
    ClayTool indicatorTool = (ClayTool)(-1);
    readonly Color[] lastIndicatorColor = new Color[2];

    // ------------------------------------------------------------------ setup

    void Awake()
    {
        h = Mathf.Max(0.001f, voxelSize);
        cells = Mathf.Max(ChunkCells, Mathf.CeilToInt((size + 2f * padding) / h));
        n = cells + 1;
        origin = new float3(-cells * h * 0.5f);
        trunc = TruncVoxels * h;
        chunksPerAxis = Mathf.CeilToInt(cells / (float)ChunkCells);
        int chunkCount = chunksPerAxis * chunksPerAxis * chunksPerAxis;

        sdf = new NativeArray<float>(n * n * n, Allocator.Persistent);
        tmp = new NativeArray<float>(n * n * n, Allocator.Persistent);
        capsules = new NativeArray<Capsule>(256, Allocator.Persistent);
        changed = new NativeArray<int>(1, Allocator.Persistent);
        labels = new NativeArray<int>(n * n * n, Allocator.Persistent);
        stack = new NativeArray<int>(n * n * n, Allocator.Persistent);
        islandResult = new NativeArray<int>(1, Allocator.Persistent);
        slabs = new NativeArray<Slab>(32, Allocator.Persistent);

        chunkVerts = new NativeList<Vertex>[chunkCount];
        chunkInds = new NativeList<int>[chunkCount];
        chunkDirty = new bool[chunkCount];
        chunkGO = new GameObject[chunkCount];
        chunkMesh = new Mesh[chunkCount];
        chunkRend = new MeshRenderer[chunkCount];
        for (int i = 0; i < chunkCount; i++)
        {
            chunkVerts[i] = new NativeList<Vertex>(512, Allocator.Persistent);
            chunkInds[i] = new NativeList<int>(1536, Allocator.Persistent);
        }

        baseRenderer = GetComponent<MeshRenderer>();
        tintBlock = new MaterialPropertyBlock();

        InitShape();
        MarkAllDirty();
        RebuildDirty();
    }

    void InitShape()
    {
        new InitJob
        {
            sdf = sdf,
            n = n,
            h = h,
            origin = origin,
            halfSize = size * 0.5f,
            sphere = startShape == ClayStartShape.Sphere ? 1 : 0,
            trunc = trunc
        }.Schedule().Complete();
    }

    // ----------------------------------------------------------------- update

    void Update()
    {
        float dt = Time.deltaTime;
        capsuleCount = 0;
        slabCount = 0;

        ProcessHand(rightSkeleton, handR);
        ProcessHand(leftSkeleton, handL);
        if (!sculptingEnabled) { capsuleCount = 0; slabCount = 0; } // placement mode: hands don't touch the clay

        if (enableGestures) UpdateGestures(dt);
        if (OVRInput.GetDown(OVRInput.Button.Three)) Undo();                       // left controller X
        if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick)) ToggleTool();     // left stick click

        if (keepSingleObject && needsCleanup && tool == ClayTool.Carve && Time.time >= nextCleanup)
        {
            nextCleanup = Time.time + cleanupInterval;
            RemoveFloatingPieces();
        }

        if (capsuleCount + slabCount > 0)
        {
            idleTime = 0f;
            if (!inStroke) BeginStroke();

            var brush = new BrushJob
            {
                sdf = sdf,
                capsules = capsules,
                capsuleCount = capsuleCount,
                n = n,
                h = h,
                origin = origin,
                trunc = trunc,
                add = tool == ClayTool.Add ? 1 : 0,
                addReach = addReach / Mathf.Max(0.0001f, transform.lossyScale.x),
                slabs = slabs,
                slabCount = slabCount,
                changed = changed
            };
            handle = ScheduleMeshing(brush.Schedule());
            pending = true;
        }
        else if (inStroke)
        {
            idleTime += dt;
            if (idleTime > strokeEndDelay) EndStroke();
        }

        UpdateIndicators();
    }

    void LateUpdate()
    {
        FinishPending();
        SyncTint();
    }

    /// <summary>Completes the carve/mesh jobs (if any) and uploads the changed chunks.</summary>
    void FinishPending()
    {
        if (!pending) return;
        handle.Complete();
        pending = false;

        if (changed[0] != 0)
        {
            strokeChanged = true;
            needsCleanup = true;
            changed[0] = 0;
        }
        for (int i = 0; i < pendingChunks.Count; i++) UploadChunk(pendingChunks[i]);
        pendingChunks.Clear();
    }

    JobHandle ScheduleMeshing(JobHandle dep)
    {
        pendingChunks.Clear();
        var handles = new NativeList<JobHandle>(Allocator.Temp);
        int cpa = chunksPerAxis;

        for (int ci = 0; ci < chunkDirty.Length; ci++)
        {
            if (!chunkDirty[ci]) continue;
            chunkDirty[ci] = false;

            int cx = ci % cpa, cy = (ci / cpa) % cpa, cz = ci / (cpa * cpa);
            var job = new ChunkMeshJob
            {
                sdf = sdf,
                n = n,
                h = h,
                origin = origin,
                chunkMin = new int3(cx, cy, cz) * ChunkCells,
                chunkSize = ChunkCells,
                verts = chunkVerts[ci],
                inds = chunkInds[ci]
            };
            handles.Add(job.Schedule(dep));
            pendingChunks.Add(ci);
        }

        JobHandle all = handles.Length > 0 ? JobHandle.CombineDependencies(handles.AsArray()) : dep;
        handles.Dispose();
        return all;
    }

    void RebuildDirty()
    {
        handle = ScheduleMeshing(default);
        pending = true;
        FinishPending();
    }

    void MarkAllDirty()
    {
        for (int i = 0; i < chunkDirty.Length; i++) chunkDirty[i] = true;
    }

    // Marks every chunk whose mesh can change when voxels v0..v1 change.
    void MarkDirty(int3 v0, int3 v1)
    {
        int3 lo = math.max(v0 - 2, new int3(0));
        int3 hi = math.min(v1 + 2, new int3(cells));
        int3 k0 = lo / ChunkCells;
        int3 k1 = math.min(hi / ChunkCells, new int3(chunksPerAxis - 1));

        for (int z = k0.z; z <= k1.z; z++)
        for (int y = k0.y; y <= k1.y; y++)
        for (int x = k0.x; x <= k1.x; x++)
            chunkDirty[x + chunksPerAxis * (y + chunksPerAxis * z)] = true;
    }

    // ---------------------------------------------------------------- chunks

    void UploadChunk(int ci)
    {
        var vl = chunkVerts[ci];
        var il = chunkInds[ci];
        int nv = vl.Length, ni = il.Length;

        if (nv == 0 || ni == 0)
        {
            if (chunkRend[ci] != null) chunkRend[ci].enabled = false;
            return;
        }

        EnsureChunkObject(ci);
        var mesh = chunkMesh[ci];
        mesh.SetVertexBufferParams(nv, Layout);
        mesh.SetVertexBufferData(vl.AsArray(), 0, 0, nv, 0, NoChecks);
        mesh.SetIndexBufferParams(ni, IndexFormat.UInt32);
        mesh.SetIndexBufferData(il.AsArray(), 0, 0, ni, NoChecks);
        mesh.subMeshCount = 1;
        mesh.SetSubMesh(0, new SubMeshDescriptor(0, ni), NoChecks);
        mesh.bounds = ChunkBounds(ci);
        chunkRend[ci].enabled = true;
    }

    void EnsureChunkObject(int ci)
    {
        if (chunkGO[ci] != null) return;

        var go = new GameObject("ClayChunk " + ci);
        go.layer = gameObject.layer;
        go.transform.SetParent(transform, false);

        var mesh = new Mesh { name = "ClayChunk " + ci, indexFormat = IndexFormat.UInt32 };
        mesh.MarkDynamic();
        go.AddComponent<MeshFilter>().sharedMesh = mesh;

        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = baseRenderer.sharedMaterial;
        mr.shadowCastingMode = ShadowCastingMode.Off;
        mr.receiveShadows = false;
        if (haveTint) mr.SetPropertyBlock(tintBlock);

        chunkGO[ci] = go;
        chunkMesh[ci] = mesh;
        chunkRend[ci] = mr;
    }

    Bounds ChunkBounds(int ci)
    {
        int cpa = chunksPerAxis;
        int3 c = new int3(ci % cpa, (ci / cpa) % cpa, ci / (cpa * cpa)) * ChunkCells;
        float3 lo = origin + (float3)(c - 1) * h;
        float3 hi = origin + (float3)(c + ChunkCells + 1) * h;
        return new Bounds((lo + hi) * 0.5f, hi - lo);
    }

    // Copies the tint that ClayCubeMover sets on this object's own renderer to every chunk renderer.
    void SyncTint()
    {
        baseRenderer.GetPropertyBlock(tintBlock);
        if (tintBlock.isEmpty) return;

        Color c = tintBlock.GetColor(BaseColorId);
        if (c == lastTint) return;
        lastTint = c;
        haveTint = true;

        for (int i = 0; i < chunkRend.Length; i++)
            if (chunkRend[i] != null) chunkRend[i].SetPropertyBlock(tintBlock);
    }

    // ------------------------------------------------------------ hand -> capsules

    void ProcessHand(OVRSkeleton skel, HandState hs)
    {
        hs.tracked = false;
        if (skel == null || !skel.IsInitialized || !skel.IsDataValid || !skel.IsDataHighConfidence)
        {
            hs.prevValid = false;
            return;
        }

        System.Array.Clear(boneHave, 0, boneHave.Length);
        var bones = skel.Bones;
        for (int i = 0; i < bones.Count; i++)
        {
            int idx = (int)bones[i].Id;
            if (idx >= 0 && idx < boneHave.Length)
            {
                bonePos[idx] = bones[i].Transform.position;
                boneHave[idx] = true;
            }
        }

        hs.tracked = true;
        xrNumbering = HandBoneIds.IsOpenXr(skel);
        int wr = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_WristRoot, xrNumbering);
        int tt = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_ThumbTip, xrNumbering);
        int it = HandBoneIds.ToIndex(OVRSkeleton.BoneId.Hand_IndexTip, xrNumbering);
        int ut = HandBoneIds.ToIndex(undoFingerTip, xrNumbering);
        int tl = HandBoneIds.ToIndex(toolFingerTip, xrNumbering);
        UpdateFlat(hs);
        if (boneHave[wr]) hs.wrist = bonePos[wr];
        hs.indexTip = boneHave[it] ? bonePos[it] : hs.wrist;
        hs.thumbUndo = (boneHave[tt] && boneHave[ut]) ? Vector3.Distance(bonePos[tt], bonePos[ut]) : 1f;
        hs.thumbTool = (boneHave[tt] && boneHave[tl]) ? Vector3.Distance(bonePos[tt], bonePos[tl]) : 1f;

        float scale = transform.lossyScale.x;

        // How far did the hand move since last frame? Sweep fast movement in sub-steps.
        float maxMove = 0f;
        if (hs.prevValid)
        {
            for (int i = 0; i < boneHave.Length; i++)
                if (boneHave[i] && hs.prevHave[i])
                    maxMove = Mathf.Max(maxMove, Vector3.Distance(bonePos[i], hs.prev[i]));
        }

        float stepSize = (tool == ClayTool.Add ? addRadius : fingerRadius) * 0.8f;
        int steps = 1;
        if (hs.prevValid && maxMove < 0.5f) // ignore tracking jumps
            steps = Mathf.Clamp(Mathf.CeilToInt(maxMove / stepSize), 1, Mathf.Max(1, maxSubSteps));

        for (int s = 1; s <= steps; s++)
        {
            float t = s / (float)steps;
            for (int i = 0; i < boneHave.Length; i++)
            {
                if (!boneHave[i]) continue;
                Vector3 w = (hs.prevValid && hs.prevHave[i]) ? Vector3.Lerp(hs.prev[i], bonePos[i], t) : bonePos[i];
                localPos[i] = transform.InverseTransformPoint(w);
            }
            BuildHandShapes(scale, hs);
        }

        for (int i = 0; i < boneHave.Length; i++)
        {
            hs.prevHave[i] = boneHave[i];
            hs.prev[i] = bonePos[i];
        }
        hs.prevValid = true;
    }

    int Idx(OVRSkeleton.BoneId id) { return HandBoneIds.ToIndex(id, xrNumbering); }

    void BuildHandShapes(float scale, HandState hs)
    {
        // A flat hand becomes one flat slab; anything else is the usual set of finger/palm capsules.
        if (hs.flat && tool == ClayTool.Carve && AddSlab(scale)) return;
        BuildHandCapsules(scale);
    }

    // Is this hand held flat with the four fingers stretched out? Uses the real (world) joint positions
    // and a little hysteresis so it does not flicker on and off.
    void UpdateFlat(HandState hs)
    {
        if (!autoFlatten || tool != ClayTool.Carve) { hs.flat = false; return; }

        int wr = Idx(OVRSkeleton.BoneId.Hand_WristRoot);
        int mi1 = Idx(OVRSkeleton.BoneId.Hand_Middle1);
        int ix1 = Idx(OVRSkeleton.BoneId.Hand_Index1);
        int pi1 = Idx(OVRSkeleton.BoneId.Hand_Pinky1);
        if (!boneHave[wr] || !boneHave[mi1] || !boneHave[ix1] || !boneHave[pi1]) { hs.flat = false; return; }

        Vector3 w = bonePos[wr];
        Vector3 f = (bonePos[mi1] - w).normalized;
        Vector3 nrm = Vector3.Cross(f, bonePos[ix1] - bonePos[pi1]).normalized;   // palm normal (sign does not matter)

        float minStraight = 1f, maxHeight = 0f;
        for (int c = 1; c < fingerChains.Length; c++)   // index, middle, ring, pinky (skip the thumb)
        {
            var chain = fingerChains[c];
            int a = Idx(chain[0]), b = Idx(chain[1]), d = Idx(chain[2]), t = Idx(chain[3]);
            if (!boneHave[a] || !boneHave[b] || !boneHave[d] || !boneHave[t]) { hs.flat = false; return; }

            float len = Vector3.Distance(bonePos[a], bonePos[b]) + Vector3.Distance(bonePos[b], bonePos[d]) +
                        Vector3.Distance(bonePos[d], bonePos[t]);
            if (len < 1e-4f) { hs.flat = false; return; }

            minStraight = Mathf.Min(minStraight, Vector3.Distance(bonePos[a], bonePos[t]) / len);
            maxHeight = Mathf.Max(maxHeight, Mathf.Abs(Vector3.Dot(bonePos[t] - w, nrm)));
        }

        bool enter = minStraight >= flatStraightEnter && maxHeight <= flatPlaneEnter;
        bool stay = minStraight >= flatStraightExit && maxHeight <= flatPlaneExit;
        hs.flat = hs.flat ? stay : enter;
    }

    // Adds one box that covers the flat hand (wrist to fingertips, across the knuckles) to the shapes
    // that carve this frame. Returns false if the hand is outside the clay volume.
    bool AddSlab(float scale)
    {
        if (slabCount >= slabs.Length) return false;

        int wr = Idx(OVRSkeleton.BoneId.Hand_WristRoot);
        int ix1 = Idx(OVRSkeleton.BoneId.Hand_Index1);
        int mi1 = Idx(OVRSkeleton.BoneId.Hand_Middle1);
        int ri1 = Idx(OVRSkeleton.BoneId.Hand_Ring1);
        int pi1 = Idx(OVRSkeleton.BoneId.Hand_Pinky1);
        int ixT = Idx(OVRSkeleton.BoneId.Hand_IndexTip);
        int miT = Idx(OVRSkeleton.BoneId.Hand_MiddleTip);
        int riT = Idx(OVRSkeleton.BoneId.Hand_RingTip);
        int piT = Idx(OVRSkeleton.BoneId.Hand_PinkyTip);

        flatIds[0] = wr; flatIds[1] = ix1; flatIds[2] = mi1; flatIds[3] = ri1; flatIds[4] = pi1;
        flatIds[5] = ixT; flatIds[6] = miT; flatIds[7] = riT; flatIds[8] = piT;
        for (int k = 0; k < flatIds.Length; k++)
            if (!boneHave[flatIds[k]]) return false;

        float3 w = localPos[wr];
        float3 f = math.normalize((float3)localPos[miT] - w);                       // along the fingers
        float3 aRaw = (float3)localPos[ix1] - (float3)localPos[pi1];
        float3 a = math.normalize(aRaw - f * math.dot(aRaw, f));                    // across the hand
        float3 nrm = math.normalize(math.cross(f, a));                              // out of the palm / back of the hand

        float fMin = float.MaxValue, fMax = float.MinValue;
        float aMin = float.MaxValue, aMax = float.MinValue;
        float hSum = 0f;
        for (int k = 0; k < flatIds.Length; k++)
        {
            float3 d = (float3)localPos[flatIds[k]] - w;
            float fd = math.dot(d, f), ad = math.dot(d, a);
            fMin = math.min(fMin, fd); fMax = math.max(fMax, fd);
            aMin = math.min(aMin, ad); aMax = math.max(aMax, ad);
            hSum += math.dot(d, nrm);
        }
        float hMean = hSum / flatIds.Length;

        float pad = flatPadding / scale;
        float fr = fingerRadius / scale;
        fMin -= pad; fMax += pad;
        aMin -= fr;  aMax += fr;

        float3 center = w + f * ((fMin + fMax) * 0.5f) + a * ((aMin + aMax) * 0.5f) + nrm * hMean;
        float3 half = new float3((aMax - aMin) * 0.5f, flatHalfThickness / scale, (fMax - fMin) * 0.5f);

        // Voxel box the slab can affect. Skip it if it is outside the volume.
        float3 ext = math.abs(a) * half.x + math.abs(nrm) * half.y + math.abs(f) * half.z;
        float3 lo = center - ext - trunc;
        float3 hi = center + ext + trunc;
        int3 v0 = math.max((int3)math.floor((lo - origin) / h), new int3(0));
        int3 v1 = math.min((int3)math.ceil((hi - origin) / h), new int3(n - 1));
        if (math.any(v0 > v1)) return false;

        slabs[slabCount++] = new Slab { center = center, ax = a, ay = nrm, az = f, half = half };

        strokeLo = math.min(strokeLo, v0);
        strokeHi = math.max(strokeHi, v1);
        MarkDirty(v0, v1);
        return true;
    }

    // Trilinear sample of the clay field at a local-space point (negative = inside the clay).
    // Outside the volume this returns the truncation value (far from the clay).
    float SampleSdf(float3 local)
    {
        float3 g = (local - origin) / h;
        int3 i0 = (int3)math.floor(g);
        if (math.any(i0 < new int3(0)) || math.any(i0 >= new int3(n - 1))) return trunc;

        float3 f = g - (float3)i0;
        int b = i0.x + n * (i0.y + n * i0.z);
        int nn = n * n;

        float c00 = math.lerp(sdf[b],           sdf[b + 1],           f.x);
        float c10 = math.lerp(sdf[b + n],       sdf[b + n + 1],       f.x);
        float c01 = math.lerp(sdf[b + nn],      sdf[b + nn + 1],      f.x);
        float c11 = math.lerp(sdf[b + nn + n],  sdf[b + nn + n + 1],  f.x);
        return math.lerp(math.lerp(c00, c10, f.y), math.lerp(c01, c11, f.y), f.z);
    }

    void BuildHandCapsules(float scale)
    {
        if (tool == ClayTool.Add)
        {
            for (int i = 0; i < tipBones.Length; i++)
            {
                int bi = HandBoneIds.ToIndex(tipBones[i], xrNumbering);
                if (bi >= boneHave.Length || !boneHave[bi]) continue;

                // Only add when the fingertip is touching the existing clay: on or just outside the
                // surface, or inside it. A fingertip floating in the air does nothing.
                if (SampleSdf(localPos[bi]) > addTouchDistance / scale) continue;
                AddCapsule(tipBones[i], tipBones[i], addRadius, scale);
            }
            return;
        }

        for (int f = 0; f < fingerChains.Length; f++)
        {
            var chain = fingerChains[f];
            for (int k = 0; k < chain.Length - 1; k++)
                AddCapsule(chain[k], chain[k + 1], fingerRadius, scale);
        }

        for (int p = 0; p < palmLinks.GetLength(0); p++)
        {
            float r = p >= 5 ? fingerRadius : palmRadius; // knuckle line is thinner
            AddCapsule(palmLinks[p, 0], palmLinks[p, 1], r, scale);
        }
    }

    void AddCapsule(OVRSkeleton.BoneId a, OVRSkeleton.BoneId b, float radiusWorld, float scale)
    {
        int ia = HandBoneIds.ToIndex(a, xrNumbering), ib = HandBoneIds.ToIndex(b, xrNumbering);
        if (ia >= boneHave.Length || ib >= boneHave.Length) return;
        if (!boneHave[ia] || !boneHave[ib]) return;
        if (capsuleCount >= capsules.Length) return;

        float3 la = localPos[ia], lb = localPos[ib];
        float r = radiusWorld / scale;

        // Voxel box the capsule can affect. Skip capsules outside the volume.
        float3 lo = math.min(la, lb) - (r + trunc);
        float3 hi = math.max(la, lb) + (r + trunc);
        int3 i0 = math.max((int3)math.floor((lo - origin) / h), new int3(0));
        int3 i1 = math.min((int3)math.ceil((hi - origin) / h), new int3(n - 1));
        if (math.any(i0 > i1)) return;

        capsules[capsuleCount++] = new Capsule { a = la, b = lb, r = r };

        strokeLo = math.min(strokeLo, i0);
        strokeHi = math.max(strokeHi, i1);
        MarkDirty(i0, i1);
    }

    // ------------------------------------------------------------ strokes + undo

    void BeginStroke()
    {
        strokeSnapshot = new NativeArray<float>(sdf, Allocator.Persistent);
        strokeChanged = false;
        inStroke = true;
        idleTime = 0f;
        strokeLo = new int3(int.MaxValue);
        strokeHi = new int3(int.MinValue);
    }

    void EndStroke()
    {
        FinishPending();
        inStroke = false;

        if (strokeChanged && strokeSnapshot.IsCreated)
        {
            undoStack.Add(strokeSnapshot);
            if (undoStack.Count > maxUndo)
            {
                undoStack[0].Dispose();
                undoStack.RemoveAt(0);
            }
            if (keepSingleObject) RemoveFloatingPieces();
            SmoothRegion();
        }
        else if (strokeSnapshot.IsCreated)
        {
            strokeSnapshot.Dispose();
        }
        strokeSnapshot = default;
        strokeChanged = false;
    }

    void SmoothRegion()
    {
        if (smoothIterations <= 0 || smoothStrength <= 0f) return;
        if (strokeLo.x > strokeHi.x) return;

        int3 lo = strokeLo - 1;
        int3 hi = strokeHi + 1;
        for (int it = 0; it < smoothIterations; it++)
        {
            new SmoothJob
            {
                sdf = sdf,
                tmp = tmp,
                n = n,
                lo = lo,
                hi = hi,
                strength = smoothStrength
            }.Schedule().Complete();
        }
        MarkDirty(lo, hi);
        RebuildDirty();
    }

    /// <summary>Undo the last stroke.</summary>
    public void Undo()
    {
        FinishPending();
        if (inStroke) EndStroke();
        if (undoStack.Count == 0) return;

        var snap = undoStack[undoStack.Count - 1];
        undoStack.RemoveAt(undoStack.Count - 1);
        sdf.CopyFrom(snap);
        snap.Dispose();

        MarkAllDirty();
        RebuildDirty();
    }

    /// <summary>Restore the starting shape and clear undo history.</summary>
    public void ResetClay()
    {
        FinishPending();
        inStroke = false;
        if (strokeSnapshot.IsCreated) strokeSnapshot.Dispose();
        strokeSnapshot = default;
        strokeChanged = false;
        ClearUndo();

        InitShape();
        MarkAllDirty();
        RebuildDirty();
    }

    /// <summary>Move the clay somewhere (e.g. onto a real object) and reset it.</summary>
    public void SpawnAt(Vector3 position, Quaternion rotation)
    {
        transform.SetPositionAndRotation(position, rotation);
        ResetClay();
    }

    /// <summary>
    /// Keeps only the largest connected piece of clay. Anything that was cut off from it is deleted,
    /// so the sculpture is always one object.
    /// </summary>
    void RemoveFloatingPieces()
    {
        FinishPending();
        needsCleanup = false;
        islandResult[0] = 0;

        new IslandJob
        {
            sdf = sdf,
            labels = labels,
            stack = stack,
            result = islandResult,
            n = n,
            trunc = trunc
        }.Schedule().Complete();

        if (islandResult[0] > 0)
        {
            strokeChanged = true;
            MarkAllDirty();
            RebuildDirty();
        }
    }

    public void SetTool(ClayTool t)
    {
        if (tool == t) return;
        tool = t;
        Debug.Log("ClayCube: tool = " + tool);
    }

    void ClearUndo()
    {
        for (int i = 0; i < undoStack.Count; i++) undoStack[i].Dispose();
        undoStack.Clear();
    }

    public void ToggleTool()
    {
        tool = tool == ClayTool.Carve ? ClayTool.Add : ClayTool.Carve;
        Debug.Log("ClayCube: tool = " + tool);
    }

    // ---------------------------------------------------------------- gestures

    bool UpdateHold(HoldState hold, bool active, bool released, float dt, float holdTime)
    {
        if (active)
        {
            hold.t += dt;
            if (!hold.fired && hold.t >= holdTime)
            {
                hold.fired = true;
                return true;
            }
        }
        else if (released)
        {
            hold.t = 0f;
            hold.fired = false;
        }
        return false;
    }

    void UpdateGestures(float dt)
    {
        var h0 = handL;
        bool near = h0.tracked && DistanceToCube(h0.wrist) < undoMinHandDistance;

        bool undoActive = h0.tracked && !near && h0.thumbUndo < undoPinchOn;
        bool undoReleased = !h0.tracked || near || h0.thumbUndo > undoPinchOff;
        if (UpdateHold(undoHold, undoActive, undoReleased, dt, undoHoldTime)) Undo();

        bool toolActive = h0.tracked && !near && h0.thumbTool < undoPinchOn;
        bool toolReleased = !h0.tracked || near || h0.thumbTool > undoPinchOff;
        if (UpdateHold(toolHold, toolActive, toolReleased, dt, toolHoldTime)) ToggleTool();
    }

    float DistanceToCube(Vector3 worldPoint)
    {
        float3 p = transform.InverseTransformPoint(worldPoint);
        float3 q = math.abs(p) - size * 0.5f;
        return math.length(math.max(q, 0f)) * transform.lossyScale.x;
    }

    // -------------------------------------------------------------- indicators

    void UpdateIndicators()
    {
        bool show = showToolIndicators && sculptingEnabled;
        if (indicators == null)
        {
            if (!show) return;
            indicators = new GameObject[2];
            indicatorBlock = new MaterialPropertyBlock();
            for (int i = 0; i < 2; i++)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                var col = go.GetComponent<Collider>();
                if (col != null) Destroy(col);
                go.name = "ClayToolIndicator";
                indicators[i] = go;
            }
        }

        float diameter = 2f * (tool == ClayTool.Add ? addRadius : fingerRadius);
        bool toolChanged = indicatorTool != tool;
        indicatorTool = tool;

        for (int i = 0; i < 2; i++)
        {
            var hs = i == 0 ? handL : handR;
            bool on = show && hs.tracked;
            if (indicators[i].activeSelf != on) indicators[i].SetActive(on);
            if (!on) continue;

            indicators[i].transform.position = hs.indexTip;
            indicators[i].transform.localScale = Vector3.one * diameter;

            // red = carve, green = add, blue = this hand is flat and acts as a flattening slab
            Color c = hs.flat ? new Color(0.3f, 0.6f, 1f)
                    : (tool == ClayTool.Carve ? new Color(1f, 0.35f, 0.3f) : new Color(0.3f, 1f, 0.4f));
            if (toolChanged || c != lastIndicatorColor[i])
            {
                lastIndicatorColor[i] = c;
                var r = indicators[i].GetComponent<Renderer>();
                r.GetPropertyBlock(indicatorBlock);
                indicatorBlock.SetColor("_BaseColor", c);
                indicatorBlock.SetColor("_Color", c);
                r.SetPropertyBlock(indicatorBlock);
            }
        }
    }

    void OnDestroy()
    {
        handle.Complete();
        if (sdf.IsCreated) sdf.Dispose();
        if (tmp.IsCreated) tmp.Dispose();
        if (capsules.IsCreated) capsules.Dispose();
        if (changed.IsCreated) changed.Dispose();
        if (labels.IsCreated) labels.Dispose();
        if (stack.IsCreated) stack.Dispose();
        if (islandResult.IsCreated) islandResult.Dispose();
        if (slabs.IsCreated) slabs.Dispose();
        if (strokeSnapshot.IsCreated) strokeSnapshot.Dispose();
        ClearUndo();

        if (chunkVerts != null)
            for (int i = 0; i < chunkVerts.Length; i++)
            {
                if (chunkVerts[i].IsCreated) chunkVerts[i].Dispose();
                if (chunkInds[i].IsCreated) chunkInds[i].Dispose();
            }

        if (indicators != null)
            for (int i = 0; i < indicators.Length; i++)
                if (indicators[i] != null) Destroy(indicators[i]);
    }

    // ------------------------------------------------------------------- jobs

    /// <summary>Starting shape as a (truncated) signed distance field. Negative = inside.</summary>
    [BurstCompile]
    struct InitJob : IJob
    {
        public NativeArray<float> sdf;
        public int n;
        public float h;
        public float3 origin;
        public float halfSize;
        public int sphere;
        public float trunc;

        public void Execute()
        {
            for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float3 p = origin + new float3(x, y, z) * h;
                float d;
                if (sphere != 0)
                {
                    d = math.length(p) - halfSize;
                }
                else
                {
                    float3 q = math.abs(p) - halfSize;
                    d = math.length(math.max(q, 0f)) + math.min(math.max(q.x, math.max(q.y, q.z)), 0f);
                }
                sdf[x + n * (y + n * z)] = math.clamp(d, -trunc, trunc);
            }
        }
    }

    /// <summary>
    /// Carve: remove clay where a capsule is (sdf = max(sdf, -d)).
    /// Add: add clay inside a capsule (sdf = min(sdf, d)).
    /// Only voxels near each capsule are touched.
    /// </summary>
    [BurstCompile]
    struct BrushJob : IJob
    {
        public NativeArray<float> sdf;
        [ReadOnly] public NativeArray<Capsule> capsules;
        public int capsuleCount;
        public int n;
        public float h;
        public float3 origin;
        public float trunc;
        public int add;
        public float addReach;
        [ReadOnly] public NativeArray<Slab> slabs;
        public int slabCount;
        public NativeArray<int> changed;

        public void Execute()
        {
            for (int c = 0; c < capsuleCount; c++)
            {
                Capsule cap = capsules[c];
                float3 ab = cap.b - cap.a;
                float abLen2 = math.max(math.dot(ab, ab), 1e-8f);

                float3 lo = math.min(cap.a, cap.b) - (cap.r + trunc);
                float3 hi = math.max(cap.a, cap.b) + (cap.r + trunc);
                int3 i0 = math.max((int3)math.floor((lo - origin) / h), new int3(0));
                int3 i1 = math.min((int3)math.ceil((hi - origin) / h), new int3(n - 1));

                for (int z = i0.z; z <= i1.z; z++)
                for (int y = i0.y; y <= i1.y; y++)
                for (int x = i0.x; x <= i1.x; x++)
                {
                    float3 p = origin + new float3(x, y, z) * h;
                    float t = math.saturate(math.dot(p - cap.a, ab) / abLen2);
                    float d = math.length(p - (cap.a + ab * t)) - cap.r;

                    int idx = x + n * (y + n * z);
                    float v = sdf[idx];
                    if (add != 0 && v > addReach) continue;   // add only next to clay that already exists
                    float nv = add != 0 ? math.min(v, d) : math.max(v, -d);
                    nv = math.clamp(nv, -trunc, trunc);
                    if (math.abs(nv - v) > 1e-6f)
                    {
                        sdf[idx] = nv;
                        changed[0] = 1;
                    }
                }
            }

            // Flat hands: remove clay inside each oriented box, which leaves a perfectly flat face.
            for (int s = 0; s < slabCount; s++)
            {
                Slab sl = slabs[s];
                float3 ext = math.abs(sl.ax) * sl.half.x + math.abs(sl.ay) * sl.half.y + math.abs(sl.az) * sl.half.z;
                float3 lo = sl.center - ext - trunc;
                float3 hi = sl.center + ext + trunc;
                int3 i0 = math.max((int3)math.floor((lo - origin) / h), new int3(0));
                int3 i1 = math.min((int3)math.ceil((hi - origin) / h), new int3(n - 1));

                for (int z = i0.z; z <= i1.z; z++)
                for (int y = i0.y; y <= i1.y; y++)
                for (int x = i0.x; x <= i1.x; x++)
                {
                    float3 p = origin + new float3(x, y, z) * h;
                    float3 q = p - sl.center;
                    float3 l = new float3(math.dot(q, sl.ax), math.dot(q, sl.ay), math.dot(q, sl.az));
                    float3 dd = math.abs(l) - sl.half;
                    float d = math.length(math.max(dd, 0f)) + math.min(math.max(dd.x, math.max(dd.y, dd.z)), 0f);

                    int idx = x + n * (y + n * z);
                    float v = sdf[idx];
                    float nv = math.clamp(math.max(v, -d), -trunc, trunc);
                    if (math.abs(nv - v) > 1e-6f)
                    {
                        sdf[idx] = nv;
                        changed[0] = 1;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Labels every connected group of inside voxels (6-connected), keeps the largest group and turns
    /// every other group into empty space.
    /// </summary>
    [BurstCompile]
    struct IslandJob : IJob
    {
        public NativeArray<float> sdf;
        public NativeArray<int> labels;
        public NativeArray<int> stack;
        public NativeArray<int> result;
        public int n;
        public float trunc;

        public void Execute()
        {
            int total = n * n * n;
            int nn = n * n;
            for (int i = 0; i < total; i++) labels[i] = 0;

            int next = 0, best = 0, bestCount = 0;
            for (int start = 0; start < total; start++)
            {
                if (sdf[start] >= 0f || labels[start] != 0) continue;

                next++;
                int count = 0;
                int sp = 0;
                stack[sp++] = start;
                labels[start] = next;

                while (sp > 0)
                {
                    int i = stack[--sp];
                    count++;
                    int x = i % n;
                    int y = (i / n) % n;
                    int z = i / nn;

                    if (x > 0)     { int j = i - 1;  if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                    if (x < n - 1) { int j = i + 1;  if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                    if (y > 0)     { int j = i - n;  if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                    if (y < n - 1) { int j = i + n;  if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                    if (z > 0)     { int j = i - nn; if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                    if (z < n - 1) { int j = i + nn; if (sdf[j] < 0f && labels[j] == 0) { labels[j] = next; stack[sp++] = j; } }
                }

                if (count > bestCount)
                {
                    bestCount = count;
                    best = next;
                }
            }

            int removed = 0;
            for (int i = 0; i < total; i++)
            {
                if (labels[i] != 0 && labels[i] != best)
                {
                    sdf[i] = trunc;
                    removed++;
                }
            }
            result[0] = removed;
        }
    }

    /// <summary>One smoothing pass over a voxel box. Rounds sharp edges slightly; keeps flat faces flat.</summary>
    [BurstCompile]
    struct SmoothJob : IJob
    {
        public NativeArray<float> sdf;
        public NativeArray<float> tmp;
        public int n;
        public int3 lo;
        public int3 hi;
        public float strength;

        public void Execute()
        {
            int3 a = math.max(lo, new int3(1));
            int3 b = math.min(hi, new int3(n - 2));
            int nn = n * n;

            for (int z = a.z; z <= b.z; z++)
            for (int y = a.y; y <= b.y; y++)
            for (int x = a.x; x <= b.x; x++)
            {
                int i = x + n * (y + n * z);
                float avg = (sdf[i - 1] + sdf[i + 1] + sdf[i - n] + sdf[i + n] + sdf[i - nn] + sdf[i + nn]) * (1f / 6f);
                tmp[i] = math.lerp(sdf[i], avg, strength);
            }

            for (int z = a.z; z <= b.z; z++)
            for (int y = a.y; y <= b.y; y++)
            for (int x = a.x; x <= b.x; x++)
            {
                int i = x + n * (y + n * z);
                sdf[i] = tmp[i];
            }
        }
    }

    /// <summary>
    /// Surface nets for one chunk of cells. Each chunk also builds the vertices of the cell row just
    /// before it, so neighbouring chunks line up without cracks.
    /// </summary>
    [BurstCompile]
    struct ChunkMeshJob : IJob
    {
        [ReadOnly] public NativeArray<float> sdf;
        public int n;
        public float h;
        public float3 origin;
        public int3 chunkMin;
        public int chunkSize;
        public NativeList<Vertex> verts;
        public NativeList<int> inds;

        static int3 CP(int i) { return new int3(i & 1, (i >> 1) & 1, (i >> 2) & 1); }

        static int3 Axis(int a)
        {
            return a == 0 ? new int3(1, 0, 0) : (a == 1 ? new int3(0, 1, 0) : new int3(0, 0, 1));
        }

        // The two corners (0-7) joined by cube edge e (0-11).
        static int2 EdgeCorners(int e)
        {
            int a = e >> 2, k = e & 3;
            int s;
            if (a == 0) s = ((k & 1) << 1) | (((k >> 1) & 1) << 2);
            else if (a == 1) s = (k & 1) | (((k >> 1) & 1) << 2);
            else s = (k & 1) | (((k >> 1) & 1) << 1);
            return new int2(s, s | (1 << a));
        }

        int Idx(int3 p) { return p.x + n * (p.y + n * p.z); }

        void Tri(int i0, int i1, int i2, float3 outward)
        {
            // Unity front faces are clockwise, and cross(e1, e2) then points at the viewer.
            float3 nn = math.cross(verts[i1].pos - verts[i0].pos, verts[i2].pos - verts[i0].pos);
            if (math.dot(nn, outward) < 0f)
            {
                int t = i1; i1 = i2; i2 = t;
            }
            inds.Add(i0);
            inds.Add(i1);
            inds.Add(i2);
        }

        public void Execute()
        {
            verts.Clear();
            inds.Clear();

            int3 c0 = math.max(chunkMin - 1, new int3(0));
            int3 c1 = math.min(chunkMin + (chunkSize - 1), new int3(n - 2));
            if (math.any(c0 > c1)) return;

            int3 dim = c1 - c0 + 1;
            var map = new NativeArray<int>(dim.x * dim.y * dim.z, Allocator.Temp);
            var v = new NativeArray<float>(8, Allocator.Temp);

            // ---- pass 1: one vertex per cell the surface passes through
            for (int z = c0.z; z <= c1.z; z++)
            for (int y = c0.y; y <= c1.y; y++)
            for (int x = c0.x; x <= c1.x; x++)
            {
                int mi = ((z - c0.z) * dim.y + (y - c0.y)) * dim.x + (x - c0.x);

                int mask = 0;
                for (int i = 0; i < 8; i++)
                {
                    int3 cp = CP(i);
                    float val = sdf[(x + cp.x) + n * ((y + cp.y) + n * (z + cp.z))];
                    v[i] = val;
                    if (val < 0f) mask |= 1 << i;
                }
                if (mask == 0 || mask == 255) { map[mi] = -1; continue; }

                float3 sum = float3.zero;
                int cnt = 0;
                for (int e = 0; e < 12; e++)
                {
                    int2 ec = EdgeCorners(e);
                    if (((mask >> ec.x) & 1) != ((mask >> ec.y) & 1))
                    {
                        float t = v[ec.x] / (v[ec.x] - v[ec.y]);
                        sum += math.lerp((float3)CP(ec.x), (float3)CP(ec.y), t);
                        cnt++;
                    }
                }

                float3 g;
                g.x = (v[1] - v[0]) + (v[3] - v[2]) + (v[5] - v[4]) + (v[7] - v[6]);
                g.y = (v[2] - v[0]) + (v[3] - v[1]) + (v[6] - v[4]) + (v[7] - v[5]);
                g.z = (v[4] - v[0]) + (v[5] - v[1]) + (v[6] - v[2]) + (v[7] - v[3]);
                float len = math.length(g);

                map[mi] = verts.Length;
                verts.Add(new Vertex
                {
                    pos = origin + (new float3(x, y, z) + sum / cnt) * h,
                    nrm = len > 1e-8f ? g / len : new float3(0f, 1f, 0f)   // sdf grows outwards
                });
            }

            // ---- pass 2: a quad for every voxel edge that crosses the surface
            for (int z = chunkMin.z; z <= c1.z; z++)
            for (int y = chunkMin.y; y <= c1.y; y++)
            for (int x = chunkMin.x; x <= c1.x; x++)
            {
                int3 p = new int3(x, y, z);
                float s0 = sdf[Idx(p)];

                for (int a = 0; a < 3; a++)
                {
                    int3 ea = Axis(a);
                    int3 eb = Axis((a + 1) % 3);
                    int3 ec = Axis((a + 2) % 3);

                    float s1 = sdf[Idx(p + ea)];
                    if ((s0 < 0f) == (s1 < 0f)) continue;

                    int3 cA = p, cB = p - eb, cC = p - eb - ec, cD = p - ec;
                    if (math.any(cB < c0) || math.any(cC < c0) || math.any(cD < c0)) continue;
                    if (math.any(cA > c1)) continue;

                    int iA = map[((cA.z - c0.z) * dim.y + (cA.y - c0.y)) * dim.x + (cA.x - c0.x)];
                    int iB = map[((cB.z - c0.z) * dim.y + (cB.y - c0.y)) * dim.x + (cB.x - c0.x)];
                    int iC = map[((cC.z - c0.z) * dim.y + (cC.y - c0.y)) * dim.x + (cC.x - c0.x)];
                    int iD = map[((cD.z - c0.z) * dim.y + (cD.y - c0.y)) * dim.x + (cD.x - c0.x)];
                    if (iA < 0 || iB < 0 || iC < 0 || iD < 0) continue;

                    float3 outward = verts[iA].nrm;
                    Tri(iA, iB, iC, outward);
                    Tri(iA, iC, iD, outward);
                }
            }

            map.Dispose();
            v.Dispose();
        }
    }
}