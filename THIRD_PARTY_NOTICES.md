# Third-Party Notices - Better Armory

Better Armory ships the weapon, ammunition, and impact payloads split out of Y4NGZ Upgrades. The
notices below cover every third-party asset inside THIS package. The Y4NGZ Upgrades package keeps
its own `THIRD_PARTY_NOTICES.md` for the assets that stayed with it (native-fist animation source
and the HotbarPlus inventory adaptation); neither notice file is a substitute for the other.

## Bullet Impact VFX with Bullet Hole Decals and Sounds

Creator: Medartimus

Pack: [Bullet Impact VFX with Bullet Hole Decals and
Sounds](https://www.fab.com/listings/eb49911a-44bb-4114-abd5-b4124fa6f3c9)

License: [Fab Standard License](https://www.fab.com/eula), acquired with source access.

Better Armory incorporates 47 selected sounds from this pack into
`y4ngz-upgrades-impactaudio.armorybundle` as compiled AudioClips only. The raw WAV files, source
pack, and Unity authoring assets are not included in the repository or release package and may not
be extracted or redistributed as a standalone asset collection. The remaining pack sounds are not
included.

The bundle's base name is deliberately unchanged from the pre-split releases: the animation API and
the weapon loaders resolve bundles by name, and a Unity bundle is keyed by its own name, so renaming
it would break every existing installation without gaining anything.

Its extension changed from `.lethalbundle` to `.armorybundle` in 1.0.3. LethalLevelLoader claims the
`.lethalbundle` glob and loads every match under `plugins/` at startup, including bundles like this
one that carry no LethalLevelLoader content; the resulting double load broke asset loading and could
hang the main menu. Nothing but Better Armory opens these files now.

## Selected fire sounds (ElevenLabs)

Sound effects generated with ElevenLabs under the ElevenLabs Starter commercial-use plan.
These assets are not CC0. `ba-fire-audio.armorybundle` contains the selected molotov lighter,
rag ignition, throw and shatter; ground-fire loop and dieout; flamethrower ignition, loop and
end; victim-local player burn loop and exposure-ending hiss. No screams or player grunts ship.
Source picks and the two loop crossfades are recorded in
`tools/unity-thirdperson/world-model/FireAudio/SOURCES.md`. Authoring sources are ignored;
the selected WAVs, scripts and SHA-256 provenance receipts are retained with the external S8
authoring evidence, not included in this package or reproducible from Git alone.

`ba-chainsaw-cut-audio.armorybundle` contains four ElevenLabs-generated chainsaw contact loops
(wood, metal, concrete, creature flesh), made under the ElevenLabs Starter commercial-use plan.
These assets are not CC0. No voices are included.

The Cryo Grenade's four sounds (`cryo_detonate.ogg`, `cryo_freeze_crack.ogg`, `cryo_shatter.ogg`,
`cryo_thaw_hiss.ogg`) were generated with ElevenLabs under the ElevenLabs Starter commercial-use
plan. These assets are not CC0.

## Fire Extinguisher

Creator: [Loïc (loichuet1)](https://sketchfab.com/loichuet1)

Model: [Fire Extinguisher](https://sketchfab.com/3d-models/fire-extinguisher-5676b179b3b744c0aaae53a3dcea2300)

License: [Creative Commons Attribution 4.0 (CC BY 4.0)](https://creativecommons.org/licenses/by/4.0/)

Better Armory ships modified world, first-person and third-person versions of this model.
The model is scaled to 0.55 m, its original hose and nozzle are replaced with a thicker hose
and larger horn, the lever is squeezed, and the photographic textures are replaced with a
flat palette derived from the original albedo.

## Y4NGZ Interactions

Better Armory plays every first-person, third-person, and live-body weapon animation through the
Y4NGZ Interactions animation API, which is a required dependency installed alongside this package
rather than bundled inside it.
