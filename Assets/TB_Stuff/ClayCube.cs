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
///  - Left thumb + middle finger: switch tool between Carve and Add (red cursor dots = carve, green = add)
/// Left controller: X = undo, left thumbstick click = switch tool.
/// ClayCubeMover (placement mode, Y / left middle pinch) works unchanged with this script.
///
/// Tint: ClayCubeMover tints this object's own renderer; this script copies that tint to the chunk meshes.
/// </summary>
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
    public float addRadius = 0.012f;
    public float toolHoldTime = 0.35f;
    [Tooltip("Thumb-to-middle distance (meters) to start the tool pinch.")]
    public float toolPinchOn = 0.035f;
    [Tooltip("Thumb-to-middle distance (meters) at which the tool pinch has released.")]
    public float toolPinchOff = 0.050f;
    [Tooltip("Left-hand fingertip that pinches with the thumb to switch tool.")]
    public OVRSkeleton.BoneId toolFingerTip = OVRSkeleton.BoneId.Hand_MiddleTip;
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
    NativeArray<int> changed;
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

        ProcessHand(rightSkeleton, handR);
        ProcessHand(leftSkeleton, handL);
        if (!sculptingEnabled) capsuleCount = 0; // placement mode: hands don't touch the clay

        UpdateGestures(dt);
        if (OVRInput.GetDown(OVRInput.Button.Three)) Undo();                       // left controller X
        if (OVRInput.GetDown(OVRInput.Button.PrimaryThumbstick)) ToggleTool();     // left stick click

        if (capsuleCount > 0)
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
        if (skel == null || !skel.IsInitialized || !skel.IsDataValid)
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
        int wr = (int)OVRSkeleton.BoneId.Hand_WristRoot;
        int tt = (int)OVRSkeleton.BoneId.Hand_ThumbTip;
        int it = (int)OVRSkeleton.BoneId.Hand_IndexTip;
        int ut = (int)undoFingerTip;
        int tl = (int)toolFingerTip;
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
            BuildHandCapsules(scale);
        }

        for (int i = 0; i < boneHave.Length; i++)
        {
            hs.prevHave[i] = boneHave[i];
            hs.prev[i] = bonePos[i];
        }
        hs.prevValid = true;
    }

    void BuildHandCapsules(float scale)
    {
        if (tool == ClayTool.Add)
        {
            for (int i = 0; i < tipBones.Length; i++)
                AddCapsule(tipBones[i], tipBones[i], addRadius, scale);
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
        int ia = (int)a, ib = (int)b;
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

        bool toolActive = h0.tracked && !near && h0.thumbTool < toolPinchOn;
        bool toolReleased = !h0.tracked || near || h0.thumbTool > toolPinchOff;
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

            if (toolChanged)
            {
                Color c = tool == ClayTool.Carve ? new Color(1f, 0.35f, 0.3f) : new Color(0.3f, 1f, 0.4f);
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
                    float nv = add != 0 ? math.min(v, d) : math.max(v, -d);
                    nv = math.clamp(nv, -trunc, trunc);
                    if (math.abs(nv - v) > 1e-6f)
                    {
                        sdf[idx] = nv;
                        changed[0] = 1;
                    }
                }
            }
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