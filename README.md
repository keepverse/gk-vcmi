# gk-vcmi — Keepverse VCMI bridge

The Keepverse-side bridge between the FusionRpg server and the VCMI fork's
asset-stream service. One responsibility: serve streamed game art to the web
client same-origin, with a player-side disk cache, and degrade to
placeholders when VCMI is not running.

## What this repo owns

- `src/Keepverse.VcmiBridge` — the `/assets/vcmi/{**rest}` proxy
  (`AssetStreamProxyEndpoints.MapAssetStreamProxy`), extracted from
  FusionRpg.Server in gk-core. It forwards to the VCMI client's loopback
  HTTP API, caches successful responses under a SHA-256 of the rest path,
  and answers `503 source_unavailable` when upstream is down.
  `?nocache=1` bypasses the read and refreshes the entry.

## What it does not own

- **Decoding/streaming of game data** — that is the C++ side in the VCMI
  fork (`keepverse/vcmi`, `client/StoryTellerAsset*`): it exports the
  player's own Heroes III data on loopback port 8791
  (`STORY_TELLER_ASSET_PORT` overrides). This bridge never links or embeds
  VCMI code; the two sides talk plain HTTP on loopback.
- **Rendering** — clip playback lives in the web client (gk-web
  `ClipStage`); this repo only moves bytes.
- **Game data** — cached bytes are the player's own game data decoded on
  their machine. The cache directory is never committed or shipped.

## Configuration

| Variable | Meaning | Default |
|---|---|---|
| `STORY_TELLER_ASSET_PORT` | VCMI asset-stream port | `8791` |
| `FUSIONRPG_ASSET_CACHE` | Explicit cache root | `$FUSIONRPG_DATA/asset-cache`, else beside the exe |

## License boundary

This bridge is AGPL-3.0-only. VCMI upstream and the Keepverse fork are
GPL-2.0-or-later. The boundary is a loopback HTTP process boundary — no
linking in either direction — so each side keeps its own license. See
`NOTICE.md`.

## Build and test

```bash
dotnet build src/Keepverse.VcmiBridge/Keepverse.VcmiBridge.csproj
dotnet test tests/Keepverse.VcmiBridge.Tests/Keepverse.VcmiBridge.Tests.csproj
```

## Install (optional)

`gk-core` does not reference this repository. FusionRpg.Server loads any bridge it finds in
`bridges/` beside its exe, or in the directory `KEEPVERSE_BRIDGES` names:

```bash
dotnet publish src/Keepverse.VcmiBridge -c Release -o <server>/bridges/Keepverse.VcmiBridge
```

Without it the server runs the same and the web client keeps its placeholder art.

## Contributing

Issues and pull requests are welcome: [contributing guide](https://github.com/keepverse/gestatome-workspace/blob/main/CONTRIBUTING.md).
