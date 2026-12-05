using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// One local wall mount (<see cref="WallMountAssets.Create"/>). Its <c>DoorTrigger</c> becomes a hold-to-use
    /// <see cref="InteractTrigger"/> on <c>InteractableObject</c> (9) tagged <c>InteractTrigger</c>, so the player's
    /// interact ray stops at the closed case and shows its hover tip; a finished hold by the local player asks
    /// <see cref="WallMountRuntime.RequestOpen"/>. <see cref="SetOpen"/> swings <c>Door</c> down, plays the latch-and-swing
    /// on a live open and turns the trigger off for good. The trigger is a NetworkBehaviour on an object with no
    /// NetworkObject; only its local <c>onInteract</c> event is used, never its RPCs.
    /// </summary>
    internal sealed class WallMountCase : MonoBehaviour
    {
        private const int InteractableLayerFallback = 9;

        private Transform _door;
        private Collider _doorTrigger;
        private InteractTrigger _trigger;
        private AudioSource _audio;
        private ulong _weaponId;
        private string _weaponName;
        private string _interactLabel;
        private bool _opened;
        private float _openElapsed;

        /// <summary>The weapon NetworkObjectId whose record owns this mount.</summary>
        internal ulong WeaponId => _weaponId;

        private void Awake()
        {
            _door = transform.Find(WallMountAssets.DoorName);
            Transform doorTrigger = transform.Find(WallMountAssets.DoorTriggerName);
            _doorTrigger = doorTrigger.GetComponent<Collider>();

            GameObject target = doorTrigger.gameObject;
            int layer = LayerMask.NameToLayer("InteractableObject");
            target.layer = layer >= 0 ? layer : InteractableLayerFallback;
            try
            {
                target.tag = "InteractTrigger";
            }
            catch
            {
            }

            _trigger = target.AddComponent<InteractTrigger>();
            _trigger.interactable = true;
            _trigger.oneHandedItemAllowed = true;
            _trigger.twoHandedItemAllowed = true;
            _trigger.holdInteraction = true;
            _trigger.timeToHold = WallMountRules.HoldSeconds;
            _trigger.timeToHoldSpeedMultiplier = 1f;
            _trigger.interactCooldown = true;
            _trigger.disableTriggerMesh = true;
            PlayerControllerB localPlayer = StartOfRound.Instance != null ? StartOfRound.Instance.localPlayerController : null;
            if (localPlayer != null)
                _trigger.hoverIcon = localPlayer.grabItemIcon;
            // A trigger added by code has no serialized events, so every event vanilla invokes is created here.
            if (_trigger.onInteract == null)
                _trigger.onInteract = new InteractEvent();
            if (_trigger.holdingInteractEvent == null)
                _trigger.holdingInteractEvent = new InteractEventFloat();
            if (_trigger.onInteractEarly == null)
                _trigger.onInteractEarly = new InteractEvent();
            if (_trigger.onStopInteract == null)
                _trigger.onStopInteract = new InteractEvent();
            if (_trigger.onCancelAnimation == null)
                _trigger.onCancelAnimation = new InteractEvent();
            if (_trigger.onInteractEarlyOtherClients == null)
                _trigger.onInteractEarlyOtherClients = new InteractEvent();
            _trigger.onInteract.AddListener(OnInteract);

            _audio = gameObject.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 1f;
            _audio.dopplerLevel = 0f;
            WeaponSoundRegistry.ApplyFoleyBus(_audio);

            // Update runs only while the door swings.
            enabled = false;
        }

        /// <summary>Ties the mount to its weapon's record; the hover tip names the weapon and the live Interact key.</summary>
        internal void Bind(ulong weaponId, string weaponName)
        {
            _weaponId = weaponId;
            _weaponName = weaponName;
            RefreshHoverTip();
        }

        /// <summary>Rewrites the hover tip when the Interact key's label changed (a rebind or a device switch).
        /// <see cref="KeyLabels.Shown"/> returns the same string while the label holds, so a steady frame
        /// compares one reference and allocates nothing.</summary>
        internal void RefreshHoverTip()
        {
            string label = KeyLabels.Shown(KeyAction.Interact);
            if (ReferenceEquals(label, _interactLabel))
                return;
            _interactLabel = label;
            _trigger.hoverTip = "Open case: " + _weaponName + " : [" + label + "]";
        }

        /// <summary>Opens the case for good: when <paramref name="live"/> the door swings down over
        /// <see cref="WallMountRules.DoorOpenSeconds"/> to the latch-and-swing sound, else it is down at once and silent; the
        /// trigger no longer stops the pickup ray.</summary>
        internal void SetOpen(bool live)
        {
            if (_opened)
                return;
            _opened = true;
            _doorTrigger.enabled = false;
            _openElapsed = 0f;
            if (!live)
            {
                SetDoor(1f);
                return;
            }

            enabled = true;
            AudioClip clip = WeaponSoundRegistry.CaseOpenClip;
            if (clip != null)
                _audio.PlayOneShot(clip);
        }

        private void Update()
        {
            _openElapsed += Time.deltaTime;
            float t = Mathf.Clamp01(_openElapsed / WallMountRules.DoorOpenSeconds);
            SetDoor(t);
            if (t >= 1f)
                enabled = false;
        }

        private void SetDoor(float t)
        {
            if (_door != null)
                _door.localRotation = Quaternion.AngleAxis(t * WallMountRules.DoorOpenDegrees, Vector3.right);
        }

        private void OnInteract(PlayerControllerB player)
        {
            StartOfRound round = StartOfRound.Instance;
            if (_opened || player == null || round == null || player != round.localPlayerController)
                return;
            WallMountRuntime.RequestOpen(_weaponId);
        }

        private void OnDestroy()
        {
            WallMountRuntime.OnMountDestroyed(this);
        }
    }
}
