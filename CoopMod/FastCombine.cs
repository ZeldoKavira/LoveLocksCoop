using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using HarmonyLib;
using LLLoader;
using Systems.Generator;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace LoveLocksCoop;

/// <summary>
/// Replaces FenceGenerator.CombineLockMeshes, which rebuilds a fence's far-away mesh (all ~1,230 locks merged)
/// after locks open. The game copied every lock's mesh, recoloured it, and merged the copies with
/// Mesh.CombineMeshes in one frame (~8 ms here, more on slower PCs). This version caches the 16 lock shapes and
/// each lock's look once, builds the merged and simplified meshes on a worker thread, and only hands the finished
/// buffers to Unity on the main thread. The result matches the game's: same vertices, colours, UVs and LODs.
/// </summary>
internal static class FastCombine
{
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> Dirty = AccessTools.FieldRefAccess<FenceGenerator, bool>("isDirty");
    private static readonly AccessTools.FieldRef<FenceGenerator, bool> Combining = AccessTools.FieldRefAccess<FenceGenerator, bool>("isCombiningMeshes");
    private static readonly AccessTools.FieldRef<FenceGenerator, GameObject> CombinedObject = AccessTools.FieldRefAccess<FenceGenerator, GameObject>("combinedObject");
    private static readonly AccessTools.FieldRef<FenceGenerator, List<List<MeshFilter>>> Batches = AccessTools.FieldRefAccess<FenceGenerator, List<List<MeshFilter>>>("combineBatches");
    private static readonly AccessTools.FieldRef<FenceGenerator, Material> VertexColorMaterial = AccessTools.FieldRefAccess<FenceGenerator, Material>("vertexColorMaterial");
    private static readonly Func<FenceGenerator, FenceGenerator.SimplifiedTemplate[]> CreateTemplates =
        AccessTools.MethodDelegate<Func<FenceGenerator, FenceGenerator.SimplifiedTemplate[]>>(AccessTools.Method(typeof(FenceGenerator), "CreateSimplifiedTemplates"));
    private static readonly Func<Mesh, Material[], Material, FenceGenerator.SimplifiedBodyData> BodyData =
        AccessTools.MethodDelegate<Func<Mesh, Material[], Material, FenceGenerator.SimplifiedBodyData>>(AccessTools.Method(typeof(FenceGenerator), "BuildSimplifiedBodyData"));
    private static readonly Action<FenceGenerator, LODGroup, Renderer, Renderer> ConfigureLods =
        AccessTools.MethodDelegate<Action<FenceGenerator, LODGroup, Renderer, Renderer>>(AccessTools.Method(typeof(FenceGenerator), "ConfigureCombinedLODs"));

    private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

    [StructLayout(LayoutKind.Sequential)]
    private struct Vtx
    {
        public Vector3 Pos;
        public Vector3 Nrm;
        public Vector4 Tan;
        public Color32 Col;
        public Vector2 Uv0;
        public Vector2 Uv1;
    }

    private static readonly VertexAttributeDescriptor[] Layout =
    {
        new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
        new(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
        new(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4),
        new(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4),
        new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
        new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2),
    };

    /// <summary>One lock shape's body geometry (only the vertices the body submeshes use).</summary>
    private sealed class Shape
    {
        public Vector3[] Pos, Nrm;
        public Vector4[] Tan;
        public Vector2[] Uv0, Uv1;
        public int[] Idx;
        public FenceGenerator.SimplifiedBodyData Body;
    }

    /// <summary>How one lock looks in the far mesh (fixed once the lock is initialised).</summary>
    private sealed class Look
    {
        public Shape Shape;
        public Color32 Color;
        public Vector2 Scale, Offset;
        public Matrix4x4 Matrix, NormalMatrix;
    }

    private sealed class Job
    {
        public FenceGenerator G;
        public List<MeshFilter> Filters;
        public int Index;
        public List<Look> Looks;
        public FenceGenerator.SimplifiedTemplate[] Templates;
        public int Verts, Indices;
        public Mesh.MeshDataArray Data;
        public bool HasData;
        public Task Build;
        public SimpleOut Simple;
        public Bounds Bounds;
        public long Started;
    }

    private sealed class SimpleOut
    {
        public Vector3[] Pos, Nrm;
        public Vector2[] Uv;
        public Color32[] Col;
        public int[] Idx;
        public Bounds Bounds;
        public int Verts, Indices;
    }

    private static readonly Dictionary<(Mesh, int), Shape> shapes = new();
    private static readonly Dictionary<MeshFilter, Look> looks = new();
    private static readonly List<Job> queue = new();
    private const double BudgetMs = 1.0;
    private const int MaxBuilding = 2;
    private static bool broken;
    public static int Built;

    // ---- entry ---------------------------------------------------------------------------------------------

    internal static bool CombinePrefix(FenceGenerator __instance)
    {
        if (broken) return true;
        try
        {
            Start(__instance);
            return false;
        }
        catch (Exception e)
        {
            Log.Error("fast mesh rebuild failed, back to the game's own", e);
            broken = true;
            Combining(__instance) = false;
            return true;
        }
    }

    private static void Start(FenceGenerator g)
    {
        if (!Dirty(g) || Combining(g)) return;
        GameObject combined = CombinedObject(g);
        if (!combined.GetComponent<LODGroup>())
        {
            Log.Warn($"fence {g.ID}: combined object has no LODGroup");
            return;
        }
        Combining(g) = true;
        Dirty(g) = false;
        var filters = new List<MeshFilter>();
        List<List<MeshFilter>> batches = Batches(g);
        for (int b = batches.Count - 1; b >= 0; b--)
        {
            List<MeshFilter> list = batches[b];
            list.RemoveAll(f => !f);
            if (list.Count == 0) { batches.RemoveAt(b); continue; }
            filters.AddRange(list);
        }
        queue.Add(new Job { G = g, Filters = filters, Looks = new List<Look>(filters.Count), Templates = CreateTemplates(g), Started = Stopwatch.GetTimestamp() });
    }

    // ---- per frame ---------------------------------------------------------------------------------------

    internal static void Update()
    {
        if (queue.Count == 0) return;
        long start = Stopwatch.GetTimestamp();
        long budget = (long)(BudgetMs * Stopwatch.Frequency / 1000.0);
        int building = 0;
        for (int q = 0; q < queue.Count; q++)
        {
            Job job = queue[q];
            try
            {
                if (!job.G)
                {
                    Abandon(job);
                    queue.RemoveAt(q--);
                    continue;
                }
                if (job.Build != null)
                {
                    if (!job.Build.IsCompleted) { building++; continue; }
                    if (job.Build.IsFaulted) throw job.Build.Exception!.InnerException ?? job.Build.Exception;
                    Finish(job);
                    queue.RemoveAt(q--);
                    continue;
                }
                if (building >= MaxBuilding) continue;
                // gather each lock's look on the main thread (cached after the first time), within the budget
                while (job.Index < job.Filters.Count)
                {
                    if (job.Index % 32 == 0 && Stopwatch.GetTimestamp() - start > budget) return;
                    MeshFilter f = job.Filters[job.Index++];
                    Look look = f ? GetLook(f, CombinedObject(job.G).transform) : null;
                    if (look == null) continue;
                    job.Looks.Add(look);
                    job.Verts += look.Shape.Pos.Length;
                    job.Indices += look.Shape.Idx.Length;
                }
                job.Data = Mesh.AllocateWritableMeshData(1);
                job.HasData = true;
                Mesh.MeshData md = job.Data[0];
                md.SetVertexBufferParams(job.Verts, Layout);
                md.SetIndexBufferParams(job.Indices, IndexFormat.UInt32);
                NativeArray<Vtx> verts = md.GetVertexData<Vtx>();
                NativeArray<uint> idx = md.GetIndexData<uint>();
                job.Build = Task.Run(() => BuildBuffers(job, verts, idx));
                building++;
            }
            catch (Exception e)
            {
                Log.Error($"fence {(job.G ? job.G.ID : -1)} mesh rebuild failed", e);
                Abandon(job);
                if (job.G) { Combining(job.G) = false; Dirty(job.G) = true; }
                queue.RemoveAt(q--);
                broken = true;
            }
        }
    }

    private static Look GetLook(MeshFilter f, Transform combined)
    {
        if (looks.TryGetValue(f, out Look look)) return look;
        Mesh mesh = f.sharedMesh;
        MeshRenderer r = f.GetComponent<MeshRenderer>();
        if (!mesh || !r) return null;
        Material[] mats = r.sharedMaterials;
        Material body = null;
        foreach (Material m in mats)
            if (m && m.name.Contains("Body", StringComparison.OrdinalIgnoreCase)) { body = m; break; }
        if (!body) return null;
        int mask = 0;
        for (int k = 0; k < mesh.subMeshCount && k < mats.Length && k < 31; k++)
            if (mats[k] == body) mask |= 1 << k;
        if (mask == 0) return null;
        if (!shapes.TryGetValue((mesh, mask), out Shape shape))
            shapes[(mesh, mask)] = shape = MakeShape(mesh, mask, mats, body);
        Matrix4x4 m4 = combined.worldToLocalMatrix * f.transform.localToWorldMatrix;
        look = new Look
        {
            Shape = shape,
            Color = body.HasProperty(BaseColorId) ? body.GetColor(BaseColorId) : Color.white,
            Scale = body.GetTextureScale(BaseMapId),
            Offset = body.GetTextureOffset(BaseMapId),
            Matrix = m4,
            NormalMatrix = m4.inverse.transpose,
        };
        looks[f] = look;
        return look;
    }

    private static Shape MakeShape(Mesh mesh, int mask, Material[] mats, Material body)
    {
        Vector3[] v = mesh.vertices, n = mesh.normals;
        Vector4[] t = mesh.tangents;
        Vector2[] uv = mesh.uv, uv2 = mesh.uv2;
        var map = new Dictionary<int, int>();
        var idx = new List<int>();
        for (int k = 0; k < mesh.subMeshCount; k++)
        {
            if ((mask & (1 << k)) == 0) continue;
            foreach (int i in mesh.GetIndices(k))
            {
                if (!map.TryGetValue(i, out int j)) map[i] = j = map.Count;
                idx.Add(j);
            }
        }
        var s = new Shape
        {
            Pos = new Vector3[map.Count], Nrm = new Vector3[map.Count], Tan = new Vector4[map.Count],
            Uv0 = new Vector2[map.Count], Uv1 = new Vector2[map.Count], Idx = idx.ToArray(),
            Body = BodyData(mesh, mats, body),
        };
        foreach (var (src, dst) in map)
        {
            s.Pos[dst] = v[src];
            if (n.Length == v.Length) s.Nrm[dst] = n[src];
            if (t.Length == v.Length) s.Tan[dst] = t[src];
            if (uv.Length == v.Length) s.Uv0[dst] = uv[src];
            if (uv2.Length == v.Length) s.Uv1[dst] = uv2[src];
        }
        return s;
    }

    // ---- worker thread -----------------------------------------------------------------------------------

    private static void BuildBuffers(Job job, NativeArray<Vtx> verts, NativeArray<uint> idx)
    {
        int vo = 0, io = 0;
        Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
        int sv = 0, si = 0;
        foreach (Look l in job.Looks)
        {
            if (l.Shape.Body.IsValid) { var t = Template(job.Templates, l.Shape.Body.Bounds.size); sv += t.Vertices.Length; si += t.Indices.Length; }
        }
        SimpleOut simple = RentSimple(sv, si);
        Vector3 smin = Vector3.positiveInfinity, smax = Vector3.negativeInfinity;
        sv = 0; si = 0;

        foreach (Look l in job.Looks)
        {
            Shape s = l.Shape;
            Matrix4x4 m = l.Matrix, nm = l.NormalMatrix;
            for (int i = 0; i < s.Pos.Length; i++)
            {
                Vector3 p = m.MultiplyPoint3x4(s.Pos[i]);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                Vector4 tan = s.Tan[i];
                Vector3 tx = m.MultiplyVector(new Vector3(tan.x, tan.y, tan.z)).normalized;
                verts[vo + i] = new Vtx
                {
                    Pos = p,
                    Nrm = nm.MultiplyVector(s.Nrm[i]).normalized,
                    Tan = new Vector4(tx.x, tx.y, tx.z, tan.w),
                    Col = l.Color,
                    Uv0 = Vector2.Scale(s.Uv0[i], l.Scale) + l.Offset,
                    Uv1 = s.Uv1[i],
                };
            }
            for (int i = 0; i < s.Idx.Length; i++) idx[io + i] = (uint)(vo + s.Idx[i]);
            vo += s.Pos.Length;
            io += s.Idx.Length;

            // simplified far-far slabs, same maths as FenceGenerator.AppendSimplifiedLock
            if (!s.Body.IsValid) continue;
            FenceGenerator.SimplifiedTemplate t = Template(job.Templates, s.Body.Bounds.size);
            Vector3 c = s.Body.Bounds.center, z = s.Body.Bounds.size;
            Matrix4x4 trs = Matrix4x4.identity;
            trs.m00 = z.x; trs.m11 = z.y; trs.m22 = z.z;
            trs.m03 = c.x; trs.m13 = c.y; trs.m23 = c.z;
            Matrix4x4 sm = m * trs;
            for (int i = 0; i < t.Vertices.Length; i++)
            {
                Vector3 p = sm.MultiplyPoint3x4(t.Vertices[i]);
                simple.Pos[sv + i] = p;
                simple.Nrm[sv + i] = m.MultiplyVector(t.Normals[i]).normalized;
                simple.Uv[sv + i] = Vector2.Scale(s.Body.UvMin + Vector2.Scale(t.Uvs[i], s.Body.UvSize), l.Scale) + l.Offset;
                simple.Col[sv + i] = l.Color;
                smin = Vector3.Min(smin, p);
                smax = Vector3.Max(smax, p);
            }
            for (int j = 0; j < t.Indices.Length; j++) simple.Idx[si + j] = sv + t.Indices[j];
            sv += t.Vertices.Length;
            si += t.Indices.Length;
        }
        job.Bounds = vo > 0 ? new Bounds((min + max) * 0.5f, max - min) : default;
        simple.Verts = sv;
        simple.Indices = si;
        simple.Bounds = sv > 0 ? new Bounds((smin + smax) * 0.5f, smax - smin) : default;
        job.Simple = simple;
    }

    // Reused buffers for the simplified mesh (it is copied into the Mesh), so rebuilds don't feed the GC.
    private static readonly System.Collections.Concurrent.ConcurrentBag<SimpleOut> pool = new();

    private static SimpleOut RentSimple(int verts, int indices)
    {
        if (!pool.TryTake(out SimpleOut s)) s = new SimpleOut { Pos = Array.Empty<Vector3>(), Idx = Array.Empty<int>() };
        if (s.Pos.Length < verts)
        {
            int n = Math.Max(verts, s.Pos.Length * 2);
            s.Pos = new Vector3[n]; s.Nrm = new Vector3[n]; s.Uv = new Vector2[n]; s.Col = new Color32[n];
        }
        if (s.Idx.Length < indices) s.Idx = new int[Math.Max(indices, s.Idx.Length * 2)];
        return s;
    }

    private static FenceGenerator.SimplifiedTemplate Template(FenceGenerator.SimplifiedTemplate[] templates, Vector3 size)
    {
        if (templates.Length == 1) return templates[0];
        int n = 0;
        if (size.y < size[n]) n = 1;
        if (size.z < size[n]) n = 2;
        return templates[n];
    }

    // ---- back on the main thread -------------------------------------------------------------------------

    private const MeshUpdateFlags Quiet = MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontResetBoneBounds |
                                          MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds;

    private static void Finish(Job job)
    {
        FenceGenerator g = job.G;
        GameObject combined = CombinedObject(g);
        Mesh.MeshData md = job.Data[0];
        md.subMeshCount = 1;
        md.SetSubMesh(0, new SubMeshDescriptor(0, job.Indices) { bounds = job.Bounds, vertexCount = job.Verts }, Quiet);
        var full = new Mesh { name = "Combined Locks", indexFormat = IndexFormat.UInt32 };
        Mesh.ApplyAndDisposeWritableMeshData(job.Data, full, Quiet);
        job.HasData = false;
        full.bounds = job.Bounds;

        SimpleOut s = job.Simple;
        var slabs = new Mesh { name = "Combined Lock Slabs", indexFormat = s.Verts > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
        slabs.SetVertices(s.Pos, 0, s.Verts, Quiet);
        slabs.SetNormals(s.Nrm, 0, s.Verts, Quiet);
        slabs.SetUVs(0, s.Uv, 0, s.Verts, Quiet);
        slabs.SetColors(s.Col, 0, s.Verts, Quiet);
        slabs.SetIndices(s.Idx, 0, s.Indices, MeshTopology.Triangles, 0, calculateBounds: false);
        slabs.bounds = s.Bounds;
        slabs.UploadMeshData(markNoLongerReadable: true);
        pool.Add(s);
        job.Simple = null;

        // the rest mirrors the end of FenceGenerator.CombineLockMeshes
        MeshFilter filter = combined.GetComponent<MeshFilter>();
        MeshRenderer renderer = combined.GetComponent<MeshRenderer>();
        Transform cubes = combined.transform.Find("Simplified Lock Cubes");
        if (!cubes)
        {
            cubes = new GameObject("Simplified Lock Cubes").transform;
            cubes.SetParent(combined.transform, worldPositionStays: false);
        }
        cubes.localPosition = Vector3.zero;
        cubes.localRotation = Quaternion.identity;
        cubes.localScale = Vector3.one;
        cubes.gameObject.layer = combined.layer;
        MeshFilter cubeFilter = cubes.GetComponent<MeshFilter>();
        if (!cubeFilter) cubeFilter = cubes.gameObject.AddComponent<MeshFilter>();
        MeshRenderer cubeRenderer = cubes.GetComponent<MeshRenderer>();
        if (!cubeRenderer) cubeRenderer = cubes.gameObject.AddComponent<MeshRenderer>();
        if (filter.sharedMesh) UnityEngine.Object.Destroy(filter.sharedMesh);
        if (cubeFilter.sharedMesh) UnityEngine.Object.Destroy(cubeFilter.sharedMesh);
        filter.sharedMesh = full;
        cubeFilter.sharedMesh = slabs;
        Material mat = VertexColorMaterial(g);
        renderer.sharedMaterial = mat;
        cubeRenderer.sharedMaterial = mat;
        cubeRenderer.shadowCastingMode = renderer.shadowCastingMode;
        cubeRenderer.receiveShadows = renderer.receiveShadows;
        cubeRenderer.lightProbeUsage = renderer.lightProbeUsage;
        cubeRenderer.reflectionProbeUsage = renderer.reflectionProbeUsage;
        cubeRenderer.renderingLayerMask = renderer.renderingLayerMask;
        cubes.gameObject.SetActive(true);
        ConfigureLods(g, combined.GetComponent<LODGroup>(), renderer, cubeRenderer);
        Combining(g) = false;
        Built++;
        if (Perf.Enabled)
            Log.Info($"fast rebuild fence {g.ID}: {job.Looks.Count} locks, {job.Verts} verts in {(Stopwatch.GetTimestamp() - job.Started) * 1000.0 / Stopwatch.Frequency:F0} ms wall");
    }

    private static void Abandon(Job job)
    {
        try { job.Build?.Wait(); } catch { }
        if (job.HasData) { job.Data.Dispose(); job.HasData = false; }
    }

    /// <summary>Drops pending rebuilds (mod unload); the fences are marked dirty so the game rebuilds them.</summary>
    internal static void Reset()
    {
        foreach (Job job in queue)
        {
            Abandon(job);
            if (job.G) { Combining(job.G) = false; Dirty(job.G) = true; }
        }
        queue.Clear();
        looks.Clear();
        shapes.Clear();
        broken = false;
    }

    /// <summary>Forget cached looks of destroyed locks (scene change).</summary>
    internal static void Prune()
    {
        var dead = new List<MeshFilter>();
        foreach (MeshFilter f in looks.Keys) if (!f) dead.Add(f);
        foreach (MeshFilter f in dead) looks.Remove(f);
    }
}
