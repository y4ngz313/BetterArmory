using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Universal procedural charred-corpse visual for any vanilla or modded <see cref="EnemyAI"/>
    /// killed by fire (Flamethrower, Ground Fire, Molotov, or lingering burn DoT).
    /// Clones every body renderer's materials to matte blackened soot with cooling molten ember
    /// cracks (HDRP/Lit and Standard compatible), plus rising char smoke and drifting embers
    /// sized to the creature's measured bounds.
    /// </summary>
    internal sealed class FireCharredEnemyVisual : MonoBehaviour
    {
        private const int CrackTexSize = 128;

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int SmoothnessId = Shader.PropertyToID("_Smoothness");
        private static readonly int GlossinessId = Shader.PropertyToID("_Glossiness");
        private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int EmissiveColorMapId = Shader.PropertyToID("_EmissiveColorMap");
        private static readonly int EmissionMapId = Shader.PropertyToID("_EmissionMap");
        private static readonly int EmissiveExposureWeightId = Shader.PropertyToID("_EmissiveExposureWeight");

        private static Texture2D _crackEmberTexture;
        private static Texture2D _softSmokeTexture;
        private static Material _smokeMaterial;
        private static Material _emberMaterial;

        private readonly List<Material> _ownedMaterials = new List<Material>();
        private ParticleSystem _smokeSystem;
        private ParticleSystem _emberSystem;
        private float _smokeBaseRate;
        private float _emberBaseRate;
        private float _startTime;
        private bool _replay;
        private bool _initialized;

        internal static void Apply(EnemyAI enemy, uint seed, bool replay)
        {
            if (enemy == null)
                return;

            FireCharredEnemyVisual existing = enemy.GetComponent<FireCharredEnemyVisual>();
            if (existing != null)
                return;

            FireCharredEnemyVisual visual = enemy.gameObject.AddComponent<FireCharredEnemyVisual>();
            visual.Initialize(enemy, seed, replay);
        }

        private void Initialize(EnemyAI enemy, uint seed, bool replay)
        {
            if (_initialized)
                return;
            _initialized = true;
            _startTime = Time.time;
            _replay = replay;

            Texture2D crackTex = GetCrackEmberTexture();
            Bounds bodyBounds = new Bounds(enemy.transform.position + Vector3.up * 0.5f, Vector3.one * 0.8f);
            bool hasBounds = false;

            Renderer[] renderers = enemy.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer)
                    continue;
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer))
                    continue;
                if (r.name.StartsWith("Y4NGZ_", StringComparison.Ordinal))
                    continue;

                if (!hasBounds)
                {
                    bodyBounds = r.bounds;
                    hasBounds = true;
                }
                else
                {
                    bodyBounds.Encapsulate(r.bounds);
                }

                Material[] shared = r.sharedMaterials;
                if (shared == null || shared.Length == 0)
                    continue;

                var cloned = new Material[shared.Length];
                for (int m = 0; m < shared.Length; m++)
                {
                    Material src = shared[m];
                    if (src == null)
                        continue;

                    Material copy = new Material(src)
                    {
                        name = "Y4NGZ_CharredEnemy_" + src.name,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    CharMaterial(copy, crackTex, seed, replay);
                    _ownedMaterials.Add(copy);
                    cloned[m] = copy;
                }
                r.sharedMaterials = cloned;
            }

            if (!replay)
                BuildSmokeAndEmbers(enemy.transform, bodyBounds);
            UpdateCooling(0f);
        }

        private void Update()
        {
            if (!_initialized)
                return;

            float age = Time.time - _startTime;
            UpdateCooling(age);
            if (_replay || age >= FireCharredEnemyRules.SmokeDurationSeconds + 2.5f)
                enabled = false;
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _ownedMaterials.Count; i++)
            {
                if (_ownedMaterials[i] != null)
                    Destroy(_ownedMaterials[i]);
            }
            _ownedMaterials.Clear();
        }

        private void UpdateCooling(float age)
        {
            float ember = FireCharredEnemyRules.EmberIntensity(age, _replay);
            // Hot core shifts from bright orange-gold down to deep cherry-red as it cools.
            Color emissive = ember > 0.001f
                ? new Color(2.6f * ember, 0.55f * ember * ember, 0.06f * ember * ember, 1f)
                : Color.black;

            for (int i = 0; i < _ownedMaterials.Count; i++)
            {
                Material mat = _ownedMaterials[i];
                if (mat == null)
                    continue;
                if (mat.HasProperty(EmissiveColorId))
                    mat.SetColor(EmissiveColorId, emissive);
                if (mat.HasProperty(EmissionColorId))
                    mat.SetColor(EmissionColorId, emissive);
            }

            float smokeFactor = FireCharredEnemyRules.SmokeRate(age, _replay);
            if (_smokeSystem != null)
            {
                ParticleSystem.EmissionModule em = _smokeSystem.emission;
                em.rateOverTime = _smokeBaseRate * smokeFactor;
                if (smokeFactor <= 0f && _smokeSystem.isEmitting)
                    _smokeSystem.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
            if (_emberSystem != null)
            {
                ParticleSystem.EmissionModule em = _emberSystem.emission;
                em.rateOverTime = _emberBaseRate * ember;
                if (ember <= 0f && _emberSystem.isEmitting)
                    _emberSystem.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
        }

        private static void CharMaterial(Material mat, Texture2D crackTex, uint seed, bool replay)
        {
            if (mat.HasProperty(BaseColorId))
                mat.SetColor(BaseColorId, CharColor(mat.GetColor(BaseColorId)));
            if (mat.HasProperty(ColorId))
                mat.SetColor(ColorId, CharColor(mat.GetColor(ColorId)));

            if (mat.HasProperty(SmoothnessId))
                mat.SetFloat(SmoothnessId, FireCharredEnemyRules.SootSmoothness);
            if (mat.HasProperty(GlossinessId))
                mat.SetFloat(GlossinessId, FireCharredEnemyRules.SootSmoothness);
            if (mat.HasProperty(MetallicId))
                mat.SetFloat(MetallicId, 0f);

            if (!replay && crackTex != null)
            {
                float tile = 1.6f + ((seed % 7u) * 0.18f);
                if (mat.HasProperty(EmissiveColorMapId))
                {
                    mat.SetTexture(EmissiveColorMapId, crackTex);
                    mat.SetTextureScale(EmissiveColorMapId, new Vector2(tile, tile));
                    mat.EnableKeyword("_EMISSIVE_COLOR_MAP");
                }
                if (mat.HasProperty(EmissionMapId))
                {
                    mat.SetTexture(EmissionMapId, crackTex);
                    mat.SetTextureScale(EmissionMapId, new Vector2(tile, tile));
                }
                if (mat.HasProperty(EmissiveExposureWeightId))
                    mat.SetFloat(EmissiveExposureWeightId, 0.85f);
                mat.EnableKeyword("_EMISSION");
            }
        }

        private static Color CharColor(Color c) => new Color(
            FireCharredEnemyRules.CharAlbedoChannel(c.r),
            FireCharredEnemyRules.CharAlbedoChannel(c.g),
            FireCharredEnemyRules.CharAlbedoChannel(c.b),
            c.a);

        private void BuildSmokeAndEmbers(Transform root, Bounds bounds)
        {
            float radius = Mathf.Clamp(bounds.extents.magnitude * 0.45f, 0.25f, 2.0f);
            float scale = Mathf.Clamp(radius / 0.65f, 0.65f, 2.2f);

            var fxRoot = new GameObject("Y4NGZ_CharredEnemyFX");
            fxRoot.transform.SetParent(root, worldPositionStays: true);
            fxRoot.transform.position = bounds.center;
            fxRoot.transform.rotation = Quaternion.identity;

            // Rising matte char smoke
            var smokeGo = new GameObject("Y4NGZ_CharSmoke");
            smokeGo.transform.SetParent(fxRoot.transform, false);
            _smokeSystem = smokeGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule sMain = _smokeSystem.main;
            sMain.loop = true;
            sMain.playOnAwake = true;
            sMain.simulationSpace = ParticleSystemSimulationSpace.World;
            sMain.startLifetime = new ParticleSystem.MinMaxCurve(1.4f, 2.3f);
            sMain.startSpeed = new ParticleSystem.MinMaxCurve(0.25f, 0.55f);
            sMain.startSize = new ParticleSystem.MinMaxCurve(0.35f * scale, 0.75f * scale);
            sMain.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.08f, 0.08f, 0.09f, 0.48f),
                new Color(0.16f, 0.15f, 0.15f, 0.35f));
            sMain.gravityModifier = -0.08f;
            sMain.maxParticles = 48;

            _smokeBaseRate = 10f * Mathf.Clamp(scale, 0.8f, 1.8f);
            ParticleSystem.EmissionModule sEmit = _smokeSystem.emission;
            sEmit.rateOverTime = _smokeBaseRate;

            ParticleSystem.ShapeModule sShape = _smokeSystem.shape;
            sShape.shapeType = ParticleSystemShapeType.Sphere;
            sShape.radius = radius * 0.65f;

            ParticleSystem.SizeOverLifetimeModule sSize = _smokeSystem.sizeOverLifetime;
            sSize.enabled = true;
            var sCurve = new AnimationCurve(
                new Keyframe(0f, 0.45f),
                new Keyframe(0.55f, 1.35f),
                new Keyframe(1f, 0f));
            sSize.size = new ParticleSystem.MinMaxCurve(1f, sCurve);

            ParticleSystemRenderer sRenderer = smokeGo.GetComponent<ParticleSystemRenderer>();
            if (sRenderer != null)
            {
                sRenderer.renderMode = ParticleSystemRenderMode.Billboard;
                Material mat = GetSmokeMaterial();
                if (mat != null)
                    sRenderer.sharedMaterial = mat;
            }

            // Drifting glowing orange embers
            var emberGo = new GameObject("Y4NGZ_CharEmbers");
            emberGo.transform.SetParent(fxRoot.transform, false);
            _emberSystem = emberGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule eMain = _emberSystem.main;
            eMain.loop = true;
            eMain.playOnAwake = true;
            eMain.simulationSpace = ParticleSystemSimulationSpace.World;
            eMain.startLifetime = new ParticleSystem.MinMaxCurve(0.7f, 1.4f);
            eMain.startSpeed = new ParticleSystem.MinMaxCurve(0.35f, 0.9f);
            eMain.startSize = new ParticleSystem.MinMaxCurve(0.03f * scale, 0.065f * scale);
            eMain.startColor = new ParticleSystem.MinMaxGradient(
                new Color(1f, 0.45f, 0.08f, 0.95f),
                new Color(1f, 0.72f, 0.18f, 0.95f));
            eMain.gravityModifier = -0.14f;
            eMain.maxParticles = 32;

            _emberBaseRate = 12f * Mathf.Clamp(scale, 0.8f, 1.6f);
            ParticleSystem.EmissionModule eEmit = _emberSystem.emission;
            eEmit.rateOverTime = _emberBaseRate;

            ParticleSystem.ShapeModule eShape = _emberSystem.shape;
            eShape.shapeType = ParticleSystemShapeType.Sphere;
            eShape.radius = radius * 0.75f;

            ParticleSystem.SizeOverLifetimeModule eSize = _emberSystem.sizeOverLifetime;
            eSize.enabled = true;
            var eCurve = new AnimationCurve(
                new Keyframe(0f, 1f),
                new Keyframe(0.7f, 0.8f),
                new Keyframe(1f, 0f));
            eSize.size = new ParticleSystem.MinMaxCurve(1f, eCurve);

            ParticleSystemRenderer eRenderer = emberGo.GetComponent<ParticleSystemRenderer>();
            if (eRenderer != null)
            {
                eRenderer.renderMode = ParticleSystemRenderMode.Billboard;
                Material mat = GetEmberMaterial();
                if (mat != null)
                    eRenderer.sharedMaterial = mat;
            }
        }

        /// <summary>Cached tileable 128x128 Voronoi ember-crack mask: dark plates, bright thin glowing seams.</summary>
        private static Texture2D GetCrackEmberTexture()
        {
            if (_crackEmberTexture != null)
                return _crackEmberTexture;

            const int cells = 6;
            var ptsX = new float[cells * cells];
            var ptsY = new float[cells * cells];
            uint rng = 0x51C3A21Du;
            for (int i = 0; i < ptsX.Length; i++)
            {
                rng = rng * 1664525u + 1013904223u;
                ptsX[i] = 0.12f + 0.76f * ((rng & 0xFFFFu) / 65535f);
                rng = rng * 1664525u + 1013904223u;
                ptsY[i] = 0.12f + 0.76f * ((rng & 0xFFFFu) / 65535f);
            }

            var tex = new Texture2D(CrackTexSize, CrackTexSize, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_CharredEnemyCrackEmber",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
            };

            var pixels = new Color32[CrackTexSize * CrackTexSize];
            for (int y = 0; y < CrackTexSize; y++)
            {
                float fy = (y / (float)CrackTexSize) * cells;
                int cy = (int)Mathf.Floor(fy);
                for (int x = 0; x < CrackTexSize; x++)
                {
                    float fx = (x / (float)CrackTexSize) * cells;
                    int cx = (int)Mathf.Floor(fx);

                    float d1 = 99f;
                    float d2 = 99f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = (cy + dy + cells) % cells;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = (cx + dx + cells) % cells;
                            int idx = ny * cells + nx;
                            float px = (cx + dx) + ptsX[idx];
                            float py = (cy + dy) + ptsY[idx];
                            float dist = Mathf.Sqrt((fx - px) * (fx - px) + (fy - py) * (fy - py));
                            if (dist < d1)
                            {
                                d2 = d1;
                                d1 = dist;
                            }
                            else if (dist < d2)
                            {
                                d2 = dist;
                            }
                        }
                    }

                    float edge = d2 - d1;
                    float glow = Mathf.Clamp01(1f - edge / 0.13f);
                    glow *= glow;
                    byte r = (byte)Mathf.RoundToInt(glow * 255f);
                    byte g = (byte)Mathf.RoundToInt(glow * glow * 190f);
                    byte b = (byte)Mathf.RoundToInt(glow * glow * glow * 65f);
                    pixels[y * CrackTexSize + x] = new Color32(r, g, b, 255);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            _crackEmberTexture = tex;
            return _crackEmberTexture;
        }

        private static Texture2D GetSoftSmokeTexture()
        {
            if (_softSmokeTexture != null)
                return _softSmokeTexture;

            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "Y4NGZ_CharSoftPuff",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var pixels = new Color32[size * size];
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float d = Mathf.Sqrt((x - half) * (x - half) + (y - half) * (y - half)) / half;
                    float t = Mathf.Clamp01(1f - d);
                    float a = t * t * (3f - 2f * t);
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            _softSmokeTexture = tex;
            return _softSmokeTexture;
        }

        private static Material GetSmokeMaterial()
        {
            if (_smokeMaterial != null)
                return _smokeMaterial;
            _smokeMaterial = WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(
                "Y4NGZ_CharSmokeMaterial",
                GetSoftSmokeTexture(),
                new Color(0.14f, 0.12f, 0.12f, 0.40f),
                additive: false);
            return _smokeMaterial;
        }

        private static Material GetEmberMaterial()
        {
            if (_emberMaterial != null)
                return _emberMaterial;
            _emberMaterial = WeaponVfxRuntimeAssets.CreateUnlitParticleMaterial(
                "Y4NGZ_CharEmberMaterial",
                GetSoftSmokeTexture(),
                new Color(2.6f, 0.90f, 0.22f, 1f),
                additive: true);
            return _emberMaterial;
        }
    }
}
