# asteroids

Generates the asteroids: shape, mesh and textures, in plain C# with no packages.

The models ship with the game, **the textures don't**: every computer makes its own, once, which keeps about 150 MB out of
each download.

| who | when |
|-----|------|
| Game Launcher (`launcher/Core/Rocks/RockBaker.cs`) | after an install, or an update that changed the rocks, with a progress bar and before Play unlocks |
| the game (`client/scripts/world/RockSkins.cs`) | when it finds some missing: run from source, started without the launcher, or the launcher's try failed. It shows blurred ones meanwhile |
| `tools/asteroid-gen.cs` | when you ask it to |

`RockCache` keeps them in `%LOCALAPPDATA%\StellarAllegianceCache`, `~/Library/Caches/StellarAllegiance` or
`~/.cache/StellarAllegiance`, 170 MB in all. Deleting that folder is harmless. A file's name holds a hash of the rock's
settings and of the code that makes textures, so **changing either makes every player's computer make them again**.

Every rock has two files in `client/assets/asteroids/`:

| file | what |
|------|------|
| `NAME.rock.json` | its settings: every number the rock is made from, noise tables included. Edit it by hand if you like |
| `NAME.glb` | the model made from them, without textures, which the game and the server load |

```bash
dotnet run tools/asteroid-gen.cs -- new asteroid-flint --kind stony --seed 12 --radius 24 --facets 10   # roll a new rock
dotnet run tools/asteroid-gen.cs -- glb asteroid-flint                                                 # make its model
dotnet run tools/asteroid-gen.cs -- textures                                                           # all textures, where the game looks for them
```

`new` takes the options in `RockRecipe.cs`. `glb` writes next to the settings, or to `--out`. To look at a rock, run the
effects viewer with `--fx=debris --fx-rock=NAME` (`client/scripts/FxShowcase.cs`). To put a new one in the game, add it to
`shared/AsteroidShapes.cs`.

## Kinds

| kind | body | look |
|------|------|------|
| `carbonaceous` | rubble | dark blue-grey, dusty |
| `regolith` | rubble | dull grey-brown dust, muted hue variation per seed |
| `stony` (Silicon) | fractured | green-white silicate with patches of rock layers |
| `uranium` | fractured | rust-orange crust with molten rock glowing in the gaps between its plates |
| `metallic` | fractured | steely fresh metal under dull dust (not used by the game) |
| `helium3` | crystal | blue-grey rock with small cyan crystals just breaking the surface |

- **Rubble** is uneven and heavily cratered, sometimes with two lobes.
- **Fractured** is cut by break planes and concave bites.
- **Crystal** is a rounded host rock with pairs of small hexagonal crystals, only slightly paler than it.

## How it works

`RockField` turns the settings into a radius for every direction. `RockMesh` and `RockTextures` both sample that one
field, so they always line up.

- **Changing the field changes every shipped rock.** Its textures would no longer fit its model. `tests/AsteroidTest`
  rebuilds all shipped models and compares. After a deliberate change, make every model again with `glb`.
- **Client and server collide with the same model**, so a changed shape has to ship to both.
- **Collision is a convex hull** of the mesh. Deep necks, big bites and long crystals leave empty space that ships
  still bump into, so keep them shallow.
- **Lava glows by itself.** The client's own rock shaders (`RockWaves`, `RockSpray`) read the glow map too.
- **Textures** are a 3072x2048 normal map and 1536x1024 colour maps. `BlockCompress` packs them for the graphics card
  (BC5 and BC7, with mipmaps), laid out as Godot's `Image.create_from_data` expects.
- **Speed:** all 13 rocks take about 25 s on an M2 Pro, 30 s on an i7-13700K and 65 s on four of its efficiency cores,
  with up to 0.9 GB of memory.
