# RLBot Core

RLBot Core is the server component of the RLBot v5 framework. It allows custom bots, scripts, and match managers to communicate with Rocket League in offline mode.

To use RLBot as a player or bot developer, please download the installer at https://rlbot.org/.

## Developer Setup

1. Install [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
1. Initialize submodules: `git submodule update --init`
1. Build: `dotnet build -c Release`

## Deployment

1. Ensure all changes are on the `master` branch.
1. Ensure the version number is correct in `RLBotCS/Main.cs`.
1. In GitHub, create a new release.
   - Name the release and the new tag after the version number, e.g. `v5.0.1`
   - Mark the release as **pre-release** initially.
   - Write/generate an appropriate change log.
1. Wait for the GitHub Actions workflow to build the release and upload it to the release page.
1. After the workflow finishes, edit the release and set it as the **latest release**.

> [!TIP]
> RLBot clients download the version tagged as the latest release. To rollback a release or otherwise change the version being distributed, simply mark an older version at the latest release in GitHub.

## Maintenance

### Formatting

This project uses the CSharpier formatter. You can run it with `dotnet csharpier format .`

### Flatbuffers

Communication with RLBotServer uses [FlatBuffers](https://flatbuffers.dev/).
The schema is held in the [flatbuffers-schema](https://github.com/RLBot/flatbuffers-schema) submodule
and used to generate FlatBuffers classes during compilation.
The generated C# files are written to `FlatBuffer/`.

Update the submodule as follows:

1. `cd flatbuffers-schema`
1. `git checkout main`
1. `git pull`

### Bridge

The `Bridge.dll` file in `RLBotCS/lib` is built from a _closed-source_ repository due to legal reasons.
It is maintained by RLBot developers who have signed an agreement with Psyonix to keep it private.

The dll file is platform-independent and works for building the project on both Windows and Linux.

### Ball predictions

The [RocketSim predictor](https://github.com/VirxEC/rocketsim-utils/tree/master/rocketsim_prediction)
models these native modes:

- Soccar
- Hoops
- Dropshot
- Snowday
- Heatseeker

The Soccar baseline for Rumble. No prediction returns for Gridiron, Knockout, the Throwback map, or an unknown mode. An unsupported ball shape also returns no prediction.

The correct binary gets loaded from
`RLBotCS/lib/rocketsim_prediction/<runtime-id>/`. A normal build loads the
shared library. A Native AOT publish links the static archive.

| Runtime identifier | Shared library                  | Static library              |
| ------------------ | ------------------------------- | --------------------------- |
| `win-x64`          | `rocketsim_prediction.dll`      | `rocketsim_prediction.lib`  |
| `linux-x64`        | `librocketsim_prediction.so`    | `librocketsim_prediction.a` |
| `osx-arm64`        | `librocketsim_prediction.dylib` | `librocketsim_prediction.a` |

To update the binaries, download them from a tagged
[predictor release](https://github.com/VirxEC/rocketsim-utils/releases).
Verify them against the release's `SHA256SUMS` before copying them. Rename each
Unix archive to `librocketsim_prediction.a` in its platform subdirectory. The
name changes, but the SHA-256 hash does not. Record the release tag with the
update. The bundled libraries match the assets from
[`rocketsim_prediction-v0.1.0`](https://github.com/VirxEC/rocketsim-utils/releases/tag/rocketsim_prediction-v0.1.0)
(`3775d60`, RocketSim 0.4.3, ABI 2).
