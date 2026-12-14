using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZUpgrades.Weapons.Control;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Frost on any frozen <see cref="EnemyAI"/> or <see cref="PlayerControllerB"/>: every body
    /// material is swapped for a copy of itself that is paler, glossy, non-metallic and lit by a faint
    /// pale-blue glow, and cold mist drifts off the target unless it is the local first-person player.
    /// The component stays on the target between freezes. Thaw, expiry, death, the round reset and
    /// despawn put back the exact material arrays the renderers had and destroy the copies.
    /// </summary>
    internal sealed class CryoFrozenVisual : MonoBehaviour
    {
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int SmoothnessId = Shader.PropertyToID("_Smoothness");
        private static readonly int SmoothnessRemapMinId = Shader.PropertyToID("_SmoothnessRemapMin");
        private static readonly int SmoothnessRemapMaxId = Shader.PropertyToID("_SmoothnessRemapMax");
        private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
        private static readonly int MetallicRemapMinId = Shader.PropertyToID("_MetallicRemapMin");
        private static readonly int MetallicRemapMaxId = Shader.PropertyToID("_MetallicRemapMax");
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        private static readonly int EmissiveExposureWeightId = Shader.PropertyToID("_EmissiveExposureWeight");
        private static readonly int AlbedoAffectEmissiveId = Shader.PropertyToID("_AlbedoAffectEmissive");

        /// <summary>Multiplies the albedo: lighter and slightly blue, so the creature's own texture
        /// reads as rime-covered. The G-buffer clamps whatever passes 1.</summary>
        private static readonly Color FrostAlbedoScale = new Color(1.20f, 1.30f, 1.42f, 1f);

        /// <summary>Pale-blue glow in screen brightness (exposure weight 0), so it lifts dark
        /// creatures the same in a dark facility and outside. Parts that already glow (eyes, lamps)
        /// keep their own emission.</summary>
        private static readonly Color FrostGlow = new Color(0.07f, 0.10f, 0.13f, 1f);

        private const float FrostSmoothness = 0.9f;

        private sealed class SavedRenderer
        {
            internal Renderer Renderer;
            internal Material[] Original;
            internal Material[] Owned;
        }

        private static bool _subscribed;

        private readonly List<SavedRenderer> _saved = new List<SavedRenderer>();
        private GameObject _mist;
        private bool _applied;

        internal static void EnsureSubscribed()
        {
            if (_subscribed)
                return;
            _subscribed = true;
            EnemyControlEffects.ChannelVisualChanged += OnEnemyChannelChanged;
            PlayerControlEffects.PlayerVisualChanged += OnPlayerChannelChanged;
        }

        private static void OnEnemyChannelChanged(EnemyAI enemy, ControlEffectKind kind, bool active)
        {
            if (kind != ControlEffectKind.CryoFreeze || enemy == null)
                return;
            SetFrozenVisual(enemy.gameObject, active, isLocalPlayerFirstPerson: false);
        }

        private static void OnPlayerChannelChanged(PlayerControllerB player, ControlEffectKind kind, bool active)
        {
            if (kind != ControlEffectKind.CryoFreeze || player == null)
                return;
            PlayerControllerB local = GameNetworkManager.Instance?.localPlayerController;
            bool isLocal = local != null && player == local;
            SetFrozenVisual(player.gameObject, active, isLocalPlayerFirstPerson: isLocal);
        }

        internal static void SetFrozenVisual(GameObject target, bool active, bool isLocalPlayerFirstPerson)
        {
            if (target == null)
                return;

            CryoFrozenVisual visual = target.GetComponent<CryoFrozenVisual>();
            if (active)
            {
                if (visual == null)
                    visual = target.AddComponent<CryoFrozenVisual>();
                visual.Apply(isLocalPlayerFirstPerson);
            }
            else if (visual != null)
            {
                visual.Restore();
            }
        }

        private void Apply(bool isLocalPlayerFirstPerson)
        {
            if (_applied)
                return;
            _applied = true;

            Bounds bounds = new Bounds(transform.position + Vector3.up * 0.9f, new Vector3(0.7f, 1.4f, 0.7f));
            bool hasBounds = false;

            Renderer[] renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer))
                    continue;
                if (r.name.StartsWith("Y4NGZ_", StringComparison.Ordinal))
                    continue;

                if (!hasBounds)
                {
                    bounds = r.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(r.bounds);
                }

                Material[] orig = r.sharedMaterials;
                if (orig == null || orig.Length == 0)
                    continue;

                var frosted = new Material[orig.Length];
                for (int m = 0; m < orig.Length; m++)
                {
                    Material src = orig[m];
                    if (src == null)
                        continue;

                    Material copy = new Material(src)
                    {
                        name = "Y4NGZ_CryoFrost_" + src.name,
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    FrostMaterial(copy);
                    frosted[m] = copy;
                }

                _saved.Add(new SavedRenderer { Renderer = r, Original = orig, Owned = frosted });
                r.sharedMaterials = frosted;
            }

            if (!isLocalPlayerFirstPerson)
                _mist = SpawnMist(transform, bounds);
        }

        private void OnDestroy() => Restore();

        private void Restore()
        {
            if (!_applied)
                return;
            _applied = false;

            for (int i = 0; i < _saved.Count; i++)
            {
                SavedRenderer s = _saved[i];
                if (s.Renderer != null)
                    s.Renderer.sharedMaterials = s.Original;
                for (int m = 0; m < s.Owned.Length; m++)
                {
                    if (s.Owned[m] != null)
                        Destroy(s.Owned[m]);
                }
            }
            _saved.Clear();

            if (_mist != null)
            {
                Destroy(_mist);
                _mist = null;
            }
        }

        /// <summary>Cold vapour drifting off the frozen target, sized to its measured bounds.</summary>
        private static GameObject SpawnMist(Transform parent, Bounds bounds)
        {
            float size = Mathf.Clamp(bounds.extents.magnitude * 0.72f, 0.55f, 2.4f);
            var mistGo = new GameObject("Y4NGZ_CryoTargetMist");
            mistGo.transform.SetParent(parent, worldPositionStays: true);
            mistGo.transform.position = bounds.center;

            ParticleSystem ps = mistGo.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.8f, 1.4f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.08f, 0.24f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.35f * size, 0.7f * size);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(0.75f, 0.95f, 1f, 0.45f),
                new Color(0.88f, 0.98f, 1f, 0.30f));
            main.gravityModifier = 0.06f;
            main.maxParticles = 24;
            ParticleSystem.EmissionModule em = ps.emission;
            em.rateOverTime = 10f;
            ParticleSystem.ShapeModule shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = Mathf.Max(0.3f, size * 0.75f);
            ParticleSystemRenderer pr = mistGo.GetComponent<ParticleSystemRenderer>();
            if (pr != null)
            {
                pr.renderMode = ParticleSystemRenderMode.Billboard;
                Material mMat = CryoContentAssets.GetMistMaterial();
                if (mMat != null)
                    pr.sharedMaterial = mMat;
            }
            return mistGo;
        }

        /// <summary>
        /// Frost through properties the creature's compiled shader already has, so no new shader
        /// variant is needed: paler albedo, a high even smoothness with or without a mask map, no
        /// metal, and on a part that does not glow already a pale-blue glow that ignores exposure and
        /// the dark albedo under it.
        /// </summary>
        private static void FrostMaterial(Material mat)
        {
            if (mat.HasProperty(BaseColorId))
                mat.SetColor(BaseColorId, mat.GetColor(BaseColorId) * FrostAlbedoScale);
            if (mat.HasProperty(ColorId))
                mat.SetColor(ColorId, mat.GetColor(ColorId) * FrostAlbedoScale);
            SetFloatIfPresent(mat, SmoothnessId, FrostSmoothness);
            SetFloatIfPresent(mat, SmoothnessRemapMinId, FrostSmoothness - 0.1f);
            SetFloatIfPresent(mat, SmoothnessRemapMaxId, FrostSmoothness);
            SetFloatIfPresent(mat, MetallicId, 0f);
            SetFloatIfPresent(mat, MetallicRemapMinId, 0f);
            SetFloatIfPresent(mat, MetallicRemapMaxId, 0f);
            if (mat.HasProperty(EmissiveColorId) && mat.GetColor(EmissiveColorId).maxColorComponent < 0.001f)
            {
                mat.SetColor(EmissiveColorId, FrostGlow);
                SetFloatIfPresent(mat, EmissiveExposureWeightId, 0f);
                SetFloatIfPresent(mat, AlbedoAffectEmissiveId, 0f);
            }
        }

        private static void SetFloatIfPresent(Material mat, int id, float value)
        {
            if (mat.HasProperty(id))
                mat.SetFloat(id, value);
        }
    }
}
