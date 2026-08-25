# Better Armory

Plugin source for **Better Armory**, a standalone weapons pack for Lethal Company: Heavy Shotgun,
Revolver, Assault Rifle, Bolt-Action Rifle, Pistol and Flame Thrower, with configurable shop
listings, interior spawns, damage and ammunition, plus an ammo HUD.

Download and play it from Thunderstore:
[Y4NGZ313/BetterArmory](https://thunderstore.io/c/lethal-company/p/Y4NGZ313/BetterArmory/).

## What is in this repository

The C# plugin source only. The weapon meshes, textures, audio and compiled Unity asset bundles the
plugin loads at runtime are not published here — they ship inside the Thunderstore package. This
tree shows how the mod works; it does not build into a playable mod on its own.

## Building

Any recent .NET SDK will do; the plugin targets `netstandard2.1`. Two properties have to point at
your machine:

| Property | What it is | Default |
| --- | --- | --- |
| `GameManagedDir` | Lethal Company's `Lethal Company_Data\Managed` folder, for the game assemblies | the standard Steam install path |
| `Y4NGZInteractionsProjectPath` | `Y4NGZInteractions.csproj` from [Y4NGZ Interactions](https://github.com/y4ngz313/Y4NGZInteractions), the animation API every weapon animates through | a sibling checkout of that repository |

```
dotnet build BetterArmory.csproj -c Release \
  -p:GameManagedDir="<path>\Lethal Company_Data\Managed" \
  -p:Y4NGZInteractionsProjectPath="<path>\Y4NGZInteractions.csproj"
```

A Release build also copies its output into a mod-manager profile through the `GaleProfile` and
`DeployTarget` properties. Override them, or ignore the copy, if you are only compiling.

## Runtime dependencies

BepInEx 5.4.2305, DawnLib, LethalCompany InputUtils, and Y4NGZ Interactions 1.0.1.

## Licensing

No open-source license is granted; this source is published for reference. See
`THIRD_PARTY_NOTICES.md` for the third-party assets the released package includes.
