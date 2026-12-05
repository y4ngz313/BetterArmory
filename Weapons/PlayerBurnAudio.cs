using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>Victim-local exposure audio only; the existing successful damage tick renews it.</summary>
    internal sealed class PlayerBurnAudio : MonoBehaviour
    {
        private const float ExposureSeconds = 0.75f;
        private const float CleanupSlackSeconds = 0.25f;
        private static PlayerBurnAudio _active;

        private PlayerControllerB _local;
        private AudioSource _audio;
        private float _leaseEndTime;
        private float _hissEndTime;
        private bool _loopStarted;
        private bool _ending;
        private bool _stopping;

        internal static void Refresh(PlayerControllerB local)
        {
            if (!IsLiveLocal(local))
            {
                if (_active != null && !IsLiveLocal(_active._local))
                    StopAll();
                return;
            }

            if (_active != null && (_active._local != local || !_active.isActiveAndEnabled))
                StopAll();
            if (_active == null)
            {
                var host = new GameObject("Y4NGZ_PlayerBurnAudio");
                host.transform.SetParent(local.transform, worldPositionStays: false);
                PlayerBurnAudio owner = host.AddComponent<PlayerBurnAudio>();
                owner._local = local;
                owner._audio = host.AddComponent<AudioSource>();
                owner._audio.playOnAwake = false;
                owner._audio.spatialBlend = 0f;
                WeaponSoundRegistry.ApplyFoleyBusGroup(owner._audio);
                _active = owner;
            }

            _active._leaseEndTime = Time.time + ExposureSeconds;
            if (_active._ending)
            {
                // A new exposure cancels the hiss on this same source, not on a detached tail.
                _active.StopAudio();
                _active._ending = false;
            }
            _active.TryStartLoop();
        }

        internal static void StopAll()
        {
            PlayerBurnAudio owner = _active;
            _active = null;
            if (owner != null)
                owner.StopAndDestroy();
        }

        private static bool IsLiveLocal(PlayerControllerB player)
        {
            if (player == null || !player.isActiveAndEnabled || !player.isPlayerControlled || player.isPlayerDead)
                return false;
            GameNetworkManager game = GameNetworkManager.Instance;
            NetworkManager network = NetworkManager.Singleton;
            return game != null && game.localPlayerController == player
                && network != null && network.IsListening && !network.ShutdownInProgress;
        }

        private void TryStartLoop()
        {
            if (_loopStarted || _audio == null)
                return;
            AudioClip clip = FireAudioAssets.Get("burn_player_loop");
            if (clip == null)
                return;
            _audio.clip = clip;
            _audio.loop = true;
            _audio.Play();
            _loopStarted = true;
        }

        private void LateUpdate()
        {
            if (_stopping)
                return;
            if (_active != this || !IsLiveLocal(_local))
            {
                StopAndDestroy();
                return;
            }

            if (_ending)
            {
                if (Time.unscaledTime >= _hissEndTime)
                    StopAndDestroy();
                return;
            }

            // Resolve expiry after ordinary damage/refresh updates; the ending latch consumes one
            // lease exactly once even when refresh lands on either side of this LateUpdate.
            if (Time.time >= _leaseEndTime)
            {
                _ending = true;
                StopAudio();
                AudioClip clip = FireAudioAssets.Get("extinguish_hiss");
                if (_audio == null || clip == null)
                {
                    StopAndDestroy();
                    return;
                }
                _audio.clip = clip;
                _audio.loop = false;
                _audio.Play();
                _hissEndTime = Time.unscaledTime + clip.length + CleanupSlackSeconds;
                return;
            }

            TryStartLoop();
        }

        private void StopAudio()
        {
            _loopStarted = false;
            _hissEndTime = 0f;
            if (_audio == null)
                return;
            _audio.Stop();
            _audio.clip = null;
        }

        private void Release()
        {
            // Deferred destruction of an old owner must never clear a replacement's ownership.
            if (_active == this)
                _active = null;
            _local = null;
            StopAudio();
        }

        private void StopAndDestroy()
        {
            if (_stopping)
                return;
            _stopping = true;
            Release();
            UnityEngine.Object.Destroy(gameObject);
        }

        private void OnDisable()
        {
            StopAndDestroy();
        }

        private void OnDestroy()
        {
            Release();
        }
    }
}
