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

Each ball forecast contains 720 future ticks at 120 Hz for the first ball.
Core starts prediction work only when a connected client requests forecasts.
Core sends game packets without waiting for ball forecasts. If a forecast is
still running, the worker keeps only the newest pending input. Clients that
request forecasts can receive them less often than game packets.

The [RocketSim predictor](https://github.com/VirxEC/rocketsim-utils/tree/master/rocketsim_prediction)
models these native modes:

- Soccar
- Hoops
- Dropshot
- Snowday
- Heatseeker

Core uses the Soccar baseline for Rumble. Core ignores Rumble power-ups.
Core returns no prediction for Gridiron, Knockout, the Throwback map, or an
unknown mode. An unsupported ball shape also returns no prediction. RocketSim
supports TheVoid, but RLBot v5 has no `GameMode` value for it, so Core cannot
select it.

The native library contains the collision meshes in compressed form. Core does
not need a mesh directory or an environment variable.

Core does not build the native library. Core reads the binaries from
`RLBotCS/lib/rocketsim_prediction/<runtime-id>/`.

| Runtime identifier | Shared library | Static library |
| --- | --- | --- |
| `win-x64` | `rocketsim_prediction.dll` | `rocketsim_prediction.lib` |
| `linux-x64` | `librocketsim_prediction.so` | `librocketsim_prediction.a` |
| `osx-arm64` | `librocketsim_prediction.dylib` | `librocketsim_prediction.a` |

Core copies the shared library into the build output. Core loads the shared
library during development and tests. Set `PublishAot=false` to also publish
the shared library.

Core links the static library during a Native AOT publish. The published
`RLBotServer` contains the predictor and needs no sidecar file. A Native AOT
publish stops with a clear error when a supported runtime identifier has no
static library. A normal `dotnet build` and `dotnet test` do not need the
static library. Core sends no forecast when the native library is absent or
incompatible.

To update the binaries, download them from a tagged
[predictor release](https://github.com/VirxEC/rocketsim-utils/releases).
Verify them against the release's `SHA256SUMS` before copying them. Rename each
Unix archive to `librocketsim_prediction.a` in its platform subdirectory. The
name changes, but the SHA-256 hash does not. Record the release tag with the
update. The bundled libraries match the assets from
[`rocketsim_prediction-v0.1.0`](https://github.com/VirxEC/rocketsim-utils/releases/tag/rocketsim_prediction-v0.1.0)
(`3775d60`, RocketSim 0.4.3, ABI 2).

Predictions do not include future car collisions, serves, or match resets.
Core discards pending forecasts based on an older touch. In Heatseeker and
Dropshot, if both teams report the latest touch at the same time, Core omits
forecasts instead of guessing the team. A later unambiguous touch or kickoff
lets forecasts resume.

Core imports live Dropshot tile damage. A forecast can show the ball crossing
the goal threshold through a broken tile, but it does not include a score or
a goal event. Core estimates kickoff age, sleep time, and pending Dropshot
damage from game packets. A forecast can differ near a puck wall contact or
a tile impact because packets lack cached contacts and complete collision
history.

RocketSim models Heatseeker backboard reversals within a forecast. For a
rebound that already happened, Core estimates the target from the motion
before and after the impact. RLBot packets do not report the contact normal
or the current target side. Missed packets and glancing contacts can still
make this estimate wrong.

### Match rejection from RLBotSim

The tracked protocol has no startup error message. RLBotSim uses a private
extension to reject a match configuration. Core reads the extension on the
simulator connection only.

- The `CoreMessage` union discriminator is 11 decimal. This value is the next
  free value after `PingResponse` (10).
- The payload is a table named `MatchRejected`.
- Table field 0 is `reason:string`. The field is required.

The extension uses the normal 2-byte big-endian length prefix. Core does not
send this message, and clients do not receive it. Core logs the reason and
clears the pending match. Core does not change the tracked schema submodule.
See `RLBotCS/Server/SimulationMatchRejection.cs`.

Core matches replies to configuration requests in order. Each sent
configuration has exactly one ordered terminal reply: `FieldInfo` or
`MatchRejected`. A stopped or replaced request keeps its place in the queue
until its reply arrives. Core discards a reply that does not belong to the
current pending request. An older simulator does not send `MatchRejected`.
Use a paired Core and simulator build to use this rejection path.

Core starts simulator agents after it receives `FieldInfo` for the accepted
configuration. Core sends `StartCommand` after `FieldInfo` and after all agents
report ready.

Core rejects a start locally when the configuration exceeds the 2-byte packet
size. The rejected request does not stay queued. If a transport failure occurs
while Core writes a frame, Core ends the simulator connection because the frame
may be partial. When Core shuts down normally, it sends `StopCommand` with
`shutdown_server=true` so RLBotSim closes the connection.
