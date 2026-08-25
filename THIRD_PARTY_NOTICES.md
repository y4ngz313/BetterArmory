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

## Y4NGZ Interactions

Better Armory plays every first-person, third-person, and live-body weapon animation through the
Y4NGZ Interactions animation API, which is a required dependency installed alongside this package
rather than bundled inside it.
