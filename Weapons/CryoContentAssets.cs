using System;
using System.IO;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Loads the Cryo Grenade world prefab from <c>ba-cryo-world.armorybundle</c> when shipped,
    /// falling back to a procedural pressurized cryogenic canister, and caches the procedural ice
    /// textures, the lit ice materials, the faceted shatter-shard mesh, and the cold mist / burst FX
    /// with their sounds.
    /// </summary>
    internal static class CryoContentAssets
    {
        internal const string BundleFileName = "ba-cryo-world.armorybundle";
        internal const string WorldPrefabName = "BA_CryoGrenade_World";

        private static AssetBundle _bundle;
        private static GameObject _worldPrefab;
        private static bool _searched;

        private static Texture2D _iceCrackTexture;
        private static Texture2D _icePatchDiscTexture;
        private static Texture2D _softMistTexture;
        private static Material _iceCrystalMaterial;
        private static Material _icePatchMaterial;
        private static Material _mistMaterial;
        private static Material _canisterMetalMat;
        private static Material _canisterCoreMat;
        private static Mesh _shardMesh;

        internal static GameObject CreateWorldVisual(Transform parent) => CreateWorldVisual(parent, out _);

        internal static GameObject CreateWorldVisual(Transform parent, out bool alongZ)
        {
            GameObject prefab = LoadWorldPrefab();
            alongZ = prefab != null;
            if (prefab != null)
            {
                GameObject visual = UnityEngine.Object.Instantiate(prefab, parent, false);
                visual.name = "Y4NGZ_CryoGrenadeVisual";
                foreach (Collider c in visual.GetComponentsInChildren<Collider>(true))
                    UnityEngine.Object.DestroyImmediate(c);
                foreach (Rigidbody rb in visual.GetComponentsInChildren<Rigidbody>(true))
                    UnityEngine.Object.DestroyImmediate(rb);
                if (parent != null)
                    SetLayerRecursive(visual.transform, parent.gameObject.layer);
                return visual;
            }

            return BuildProceduralCanisterVisual(parent);
        }

        internal static Texture2D GetIceCrackTexture()
        {
            if (_iceCrackTexture != null)
                return _iceCrackTexture;

            const int sz = 128;
            const int cells = 7;
            var ptsX = new float[cells * cells];
            var ptsY = new float[cells * cells];
            uint rng = 0x71F0C39Bu;
            for (int i = 0; i < ptsX.Length; i++)
            {
                rng = rng * 1664525u + 1013904223u;
                ptsX[i] = 0.1f + 0.8f * ((rng & 0xFFFFu) / 65535f);
                rng = rng * 1664525u + 1013904223u;
                ptsY[i] = 0.1f + 0.8f * ((rng & 0xFFFFu) / 65535f);
            }

            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_CryoIceCrackTex",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
            };
            var px = new Color32[sz * sz];
            for (int y = 0; y < sz; y++)
            {
                float fy = (y / (float)sz) * cells;
                int cy = (int)Mathf.Floor(fy);
                for (int x = 0; x < sz; x++)
                {
                    float fx = (x / (float)sz) * cells;
                    int cx = (int)Mathf.Floor(fx);
                    float d1 = 99f, d2 = 99f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = (cy + dy + cells) % cells;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = (cx + dx + cells) % cells;
                            int idx = ny * cells + nx;
                            float pxPos = (cx + dx) + ptsX[idx];
                            float pyPos = (cy + dy) + ptsY[idx];
                            float dist = Mathf.Sqrt((fx - pxPos) * (fx - pxPos) + (fy - pyPos) * (fy - pyPos));
                            if (dist < d1) { d2 = d1; d1 = dist; }
                            else if (dist < d2) { d2 = dist; }
                        }
                    }

                    float edge = Mathf.Clamp01(1f - (d2 - d1) / 0.12f);
                    float frost = Mathf.Clamp01(0.55f + 0.45f * edge);
                    byte r = (byte)Mathf.RoundToInt(Mathf.Lerp(145f, 238f, frost));
                    byte g = (byte)Mathf.RoundToInt(Mathf.Lerp(212f, 252f, frost));
                    byte b = (byte)Mathf.RoundToInt(Mathf.Lerp(248f, 255f, frost));
                    px[y * sz + x] = new Color32(r, g, b, 255);
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _iceCrackTexture = tex;
            return _iceCrackTexture;
        }

        /// <summary>
        /// The floor patch: frosted, cracked ice whose edge wanders and breaks into rime flecks
        /// instead of ending in a circle. Clear blue ice lets the floor show through, white rime and
        /// cracks sit on top, and the fine cracks crowd toward the impact point.
        /// </summary>
        internal static Texture2D GetIcePatchDiscTexture()
        {
            if (_icePatchDiscTexture != null)
                return _icePatchDiscTexture;

            const int sz = 256;
            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, true)
            {
                name = "Y4NGZ_CryoIcePatchDisc",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 4,
            };
            var clearIce = new Color(0.60f, 0.80f, 0.93f, 0.34f);
            var rime = new Color(0.92f, 0.96f, 1.00f, 0.80f);
            var crackLine = new Color(0.98f, 0.99f, 1.00f, 0.95f);
            var px = new Color32[sz * sz];
            float half = (sz - 1) * 0.5f;
            for (int y = 0; y < sz; y++)
            {
                float v = (y - half) / half;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x - half) / half;
                    float r = Mathf.Sqrt(u * u + v * v);

                    // The sheet ends between 0.66 and 0.94 of the radius; rime flecks thin out past it.
                    float edge = 0.66f + 0.28f * Fbm(u * 2.3f + 11.7f, v * 2.3f + 3.1f);
                    float sheet = Mathf.Clamp01((edge - r) / 0.18f);
                    float flecks = Mathf.Clamp01((edge + 0.12f - r) / 0.12f)
                        * Mathf.Clamp01((Fbm(u * 14f + 5.3f, v * 14f + 9.9f) - 0.58f) * 6f);
                    float coverage = Mathf.Max(sheet * sheet * (3f - 2f * sheet), flecks * 0.8f);
                    if (coverage <= 0f)
                    {
                        px[y * sz + x] = new Color32(255, 255, 255, 0);
                        continue;
                    }

                    float frost = Mathf.Clamp01((Fbm(u * 5f - 4.2f, v * 5f + 7.6f) - 0.42f) * 2.4f);
                    float crack = Mathf.Max(
                        CrackLine(u * 3.2f, v * 3.2f, 0x02F6E2B1u, 0.06f),
                        0.75f * Mathf.Clamp01(1f - r * 1.4f) * CrackLine(u * 8f, v * 8f, 0x68E31DA4u, 0.08f));
                    Color c = Color.Lerp(Color.Lerp(clearIce, rime, frost), crackLine, crack);
                    c.a *= coverage;
                    px[y * sz + x] = c;
                }
            }
            tex.SetPixels32(px);
            tex.Apply(true, true);
            _icePatchDiscTexture = tex;
            return _icePatchDiscTexture;
        }

        /// <summary>Lit, so the shatter shards catch the room's light and the flashlight.</summary>
        internal static Material GetIceCrystalMaterial()
        {
            if (_iceCrystalMaterial != null)
                return _iceCrystalMaterial;

            _iceCrystalMaterial = WeaponVfxRuntimeAssets.CreateLitTransparentMaterial(
                "Y4NGZ_CryoCrystalMat",
                GetIceCrackTexture(),
                new Color(0.68f, 0.92f, 1.0f, 0.84f),
                smoothness: 0.85f);
            return _iceCrystalMaterial;
        }

        /// <summary>Lit and glossy like wet ice; its <c>_BaseColor</c> alpha fades the patch out.</summary>
        internal static Material GetIcePatchMaterial()
        {
            if (_icePatchMaterial != null)
                return _icePatchMaterial;

            _icePatchMaterial = WeaponVfxRuntimeAssets.CreateLitTransparentMaterial(
                "Y4NGZ_CryoIcePatchMat",
                GetIcePatchDiscTexture(),
                Color.white,
                smoothness: 0.88f);
            return _icePatchMaterial;
        }

        internal static Material GetMistMaterial()
        {
            if (_mistMaterial != null)
                return _mistMaterial;

            _mistMaterial = WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(
                "Y4NGZ_CryoMistMat",
                GetSoftMistTexture(),
                new Color(0.78f, 0.95f, 1.0f, 0.40f),
                additive: false);
            return _mistMaterial;
        }

        /// <summary>Sharp irregular faceted 3D ice shard mesh (for shatter chunks).</summary>
        internal static Mesh GetShardMesh()
        {
            if (_shardMesh != null)
                return _shardMesh;

            Vector3[] verts =
            {
                new Vector3(0f, 0.22f, 0f),
                new Vector3(0.14f, 0.04f, 0.08f),
                new Vector3(-0.04f, 0.05f, 0.15f),
                new Vector3(-0.15f, 0.02f, -0.02f),
                new Vector3(0.05f, 0.01f, -0.14f),
                new Vector3(0.02f, -0.19f, 0.01f),
            };
            int[] tris =
            {
                0, 2, 1, 0, 3, 2, 0, 4, 3, 0, 1, 4,
                5, 1, 2, 5, 2, 3, 5, 3, 4, 5, 4, 1,
            };
            _shardMesh = BuildFlatFacetMesh("Y4NGZ_CryoIceShard", verts, tris);
            return _shardMesh;
        }

        internal static void SpawnBurstCloud(Vector3 position, float radius, string audioCue, float volume)
        {
            var host = new GameObject("Y4NGZ_CryoBurstFX");
            host.transform.position = position;

            ParticleSystem ps = host.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = ps.main;
            main.loop = false;
            main.duration = 0.4f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.85f, 1.55f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(radius * 0.9f, radius * 1.8f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.38f, 0.80f);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.75f, 0.95f, 1f, 0.60f),
                new Color(0.90f, 0.98f, 1f, 0.42f));
            main.gravityModifier = 0.12f;
            main.maxParticles = 64;

            ParticleSystem.EmissionModule em = ps.emission;
            em.rateOverTime = 0f;
            em.SetBursts(new[] { new ParticleSystem.Burst(0f, 44) });

            ParticleSystem.ShapeModule shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.25f;

            ParticleSystem.LimitVelocityOverLifetimeModule limit = ps.limitVelocityOverLifetime;
            limit.enabled = true;
            limit.limit = 1.1f;
            limit.dampen = 0.28f;

            ParticleSystem.SizeOverLifetimeModule size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 0.45f), new Keyframe(0.45f, 1.5f), new Keyframe(1f, 0f)));

            ParticleSystemRenderer renderer = host.GetComponent<ParticleSystemRenderer>();
            if (renderer != null)
            {
                renderer.renderMode = ParticleSystemRenderMode.Billboard;
                Material mat = GetMistMaterial();
                if (mat != null)
                    renderer.sharedMaterial = mat;
            }

            ps.Play();
            PlayOneShotAt(host, audioCue, volume);
            UnityEngine.Object.Destroy(host, 2.5f);
        }

        internal static void PlayOneShotAt(GameObject host, string cue, float volume)
        {
            if (host == null || string.IsNullOrEmpty(cue))
                return;
            AudioClip clip = WeaponSoundRegistry.GetEffectClip(cue);
            if (clip == null)
                return;

            AudioSource src = host.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = false;
            src.spatialBlend = 1f;
            src.dopplerLevel = 0f;
            src.rolloffMode = AudioRolloffMode.Linear;
            src.minDistance = CryoGrenadeRules.SoundMinDistance;
            src.maxDistance = CryoGrenadeRules.SoundMaxDistance;
            WeaponSoundRegistry.ApplyFoleyBusGroup(src);
            src.PlayOneShot(clip, volume);
        }

        private static GameObject BuildProceduralCanisterVisual(Transform parent)
        {
            var root = new GameObject("Y4NGZ_CryoGrenadeVisual");
            if (parent != null)
                root.transform.SetParent(parent, false);

            GameObject core = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            core.name = "CryoCore";
            UnityEngine.Object.DestroyImmediate(core.GetComponent<Collider>());
            core.transform.SetParent(root.transform, false);
            core.transform.localScale = new Vector3(0.082f, 0.085f, 0.082f);
            Renderer cr = core.GetComponent<Renderer>();
            if (cr != null)
                cr.sharedMaterial = GetCanisterMat(ref _canisterCoreMat, "Y4NGZ_CryoCoreMat", new Color(0.50f, 0.88f, 1.0f), 0.9f, new Color(0.25f, 0.85f, 1.25f));

            GameObject topCap = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            topCap.name = "TopCap";
            UnityEngine.Object.DestroyImmediate(topCap.GetComponent<Collider>());
            topCap.transform.SetParent(root.transform, false);
            topCap.transform.localPosition = new Vector3(0f, 0.075f, 0f);
            topCap.transform.localScale = new Vector3(0.092f, 0.025f, 0.092f);
            Renderer tr = topCap.GetComponent<Renderer>();
            if (tr != null)
                tr.sharedMaterial = GetCanisterMat(ref _canisterMetalMat, "Y4NGZ_CryoMetalMat", new Color(0.26f, 0.30f, 0.35f), 0.72f, Color.black);

            GameObject botCap = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            botCap.name = "BottomCap";
            UnityEngine.Object.DestroyImmediate(botCap.GetComponent<Collider>());
            botCap.transform.SetParent(root.transform, false);
            botCap.transform.localPosition = new Vector3(0f, -0.075f, 0f);
            botCap.transform.localScale = new Vector3(0.092f, 0.025f, 0.092f);
            Renderer br = botCap.GetComponent<Renderer>();
            if (br != null)
                br.sharedMaterial = _canisterMetalMat;

            if (parent != null)
                SetLayerRecursive(root.transform, parent.gameObject.layer);
            return root;
        }

        private static Material GetCanisterMat(ref Material cache, string name, Color albedo, float smooth, Color emissive)
        {
            if (cache != null) return cache;
            Shader shader = Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
            if (shader == null) return null;
            var mat = new Material(shader) { name = name, hideFlags = HideFlags.HideAndDontSave };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", albedo);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", albedo);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smooth);
            if (emissive.maxColorComponent > 0.01f)
            {
                if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", emissive);
                if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", emissive);
                mat.EnableKeyword("_EMISSION");
            }
            cache = mat;
            return cache;
        }

        private static Mesh BuildFlatFacetMesh(string name, Vector3[] rawVerts, int[] rawTris)
        {
            var splitVerts = new Vector3[rawTris.Length];
            var splitUvs = new Vector2[rawTris.Length];
            var splitTris = new int[rawTris.Length];
            for (int i = 0; i < rawTris.Length; i++)
            {
                Vector3 v = rawVerts[rawTris[i]];
                splitVerts[i] = v;
                splitUvs[i] = new Vector2(v.x * 2.5f + 0.5f, v.y * 2.5f + 0.5f);
                splitTris[i] = i;
            }
            var mesh = new Mesh { name = name, hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = splitVerts;
            mesh.uv = splitUvs;
            mesh.triangles = splitTris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>fBm of four value-noise octaves, in [0, 1].</summary>
        private static float Fbm(float x, float y) =>
            0.5333f * ValueNoise(x, y)
            + 0.2667f * ValueNoise(x * 2.03f, y * 2.03f)
            + 0.1333f * ValueNoise(x * 4.01f, y * 4.01f)
            + 0.0667f * ValueNoise(x * 8.05f, y * 8.05f);

        private static float ValueNoise(float x, float y)
        {
            int x0 = Mathf.FloorToInt(x);
            int y0 = Mathf.FloorToInt(y);
            float tx = x - x0;
            float ty = y - y0;
            tx = tx * tx * (3f - 2f * tx);
            ty = ty * ty * (3f - 2f * ty);
            const uint seed = 0x9E3779B9u;
            return Mathf.Lerp(
                Mathf.Lerp(Hash01(x0, y0, seed), Hash01(x0 + 1, y0, seed), tx),
                Mathf.Lerp(Hash01(x0, y0 + 1, seed), Hash01(x0 + 1, y0 + 1, seed), tx),
                ty);
        }

        /// <summary>1 on a Voronoi cell border (a crack line), falling to 0 within
        /// <paramref name="width"/> cell units of it.</summary>
        private static float CrackLine(float x, float y, uint seed, float width)
        {
            int cx = Mathf.FloorToInt(x);
            int cy = Mathf.FloorToInt(y);
            float d1 = float.MaxValue;
            float d2 = float.MaxValue;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int gx = cx + dx;
                    int gy = cy + dy;
                    float fx = gx + Hash01(gx, gy, seed) - x;
                    float fy = gy + Hash01(gx, gy, seed ^ 0xA5A5A5A5u) - y;
                    float d = Mathf.Sqrt(fx * fx + fy * fy);
                    if (d < d1) { d2 = d1; d1 = d; }
                    else if (d < d2) { d2 = d; }
                }
            }
            return Mathf.Clamp01(1f - (d2 - d1) / width);
        }

        private static float Hash01(int x, int y, uint seed)
        {
            unchecked
            {
                uint h = ((uint)x * 0x8DA6B343u) ^ ((uint)y * 0xD8163841u) ^ seed;
                h ^= h >> 13;
                h *= 0x5BD1E995u;
                h ^= h >> 15;
                return (h & 0xFFFFFFu) / 16777215f;
            }
        }

        internal static Texture2D GetSoftMistTexture()
        {
            if (_softMistTexture != null) return _softMistTexture;
            const int sz = 64;
            var tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_CryoSoftMist",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var px = new Color32[sz * sz];
            float c = (sz - 1) * 0.5f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float d = Mathf.Sqrt((x - c) * (x - c) + (y - c) * (y - c)) / c;
                    float t = Mathf.Clamp01(1f - d);
                    float a = t * t * (3f - 2f * t);
                    px[y * sz + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _softMistTexture = tex;
            return _softMistTexture;
        }

        private static GameObject LoadWorldPrefab()
        {
            if (_worldPrefab != null) return _worldPrefab;
            if (_searched) return null;
            _searched = true;

            try
            {
                string path = Path.Combine(
                    Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty, BundleFileName);
                if (BundleFiles.FindOrLoad(path, out _bundle) != BundleSource.NoFile && _bundle != null)
                    _worldPrefab = _bundle.LoadAsset<GameObject>(WorldPrefabName);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning("[Cryo] loading world bundle failed (using procedural canister): " + e.Message);
            }
            return _worldPrefab;
        }

        private static void SetLayerRecursive(Transform t, int layer)
        {
            t.gameObject.layer = layer;
            for (int i = 0; i < t.childCount; i++)
                SetLayerRecursive(t.GetChild(i), layer);
        }
    }
}
