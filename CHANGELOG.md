# Changelog

## 0.12.3 (2026-12-05)

- **Streamlined `Alt+C` Scout Handbook UI**: Reorganized into 4 focused tabs (`General & Play`, `Appearance`, `Voice & Co-op`, `Offline & Link`), updated window title, removed debug/animation test tools and grip-hand import options, moved verbose balance explanations to the README, and added an offline-only Coopanion setup notice (auto-hides when connected).
- **40-Player Lobby Voice Guardrails**: Added PEAK-native distance falloff and mute filtering for multiplayer voice capture, defaulting to `50m` teammate range cutoff (avoiding PEAK's 60m valley echo) and a cap of the `6` nearest active teammate tracks (with `3m` hysteresis).
- **Ledge Helping Hand & Balance Tiers**: Added everyday climbing helping hand (`lend_hand` / `escort_climb` / `cancel_hand`) with physical wall-clearance probing and vanilla pull feel (`3.6m / force 65` solo; `3.4m / force 58` co-op), campfire-segmented quotas & cooldowns, and co-op stranded yielding (`20m` teammate radius).
- **Solo Push-to-Talk Audio Support**: Added solo-only raw WAV capture flag for compatible Coopanion setups (strictly disabled in multiplayer).

## 0.12.1 (2026-12-03)

- **Host-Authoritative Co-op Sync & Prank Fixes**: Routed non-host bag swaps, deployables (ropes, rope shooters, pitons, vines, magic beans, shelf shrooms, flares, constructables), cactus/thorn unsticking, and prank physics through `MasterItemRelay` to prevent item duplication and client collider drift; added swept snowball collision and snowpile scavenging.
- **Fixed Co-op Sacrifice Revive Ragdoll/Mute Bug**: Resolved `RPCA_UnPassOut` + `PushAll()` race condition and switched confirmed-dead revives to vanilla `ReviveCharacter` RPC with post-transition backup sync.
- **Push-to-Wake Hotkey & Rendering/TTS Polish**: Added `Mouse5` Push-to-Wake hotkey, URP hardware depth occlusion for remote teammates' companions, and anti-truncation audio tail padding.

## 0.12.0 (2026-11-30)

- **Built-in Golden Spirit Grip & Standalone Auto-Aid**: Reused PEAK's native hand mesh with dual-layer translucent golden spirit shading (zero external files); added full configurable offline auto-aid (double-ping deploy, zero-waste food/heals, stamina rescue, thorn/cactus pluck, auto-lantern, safe prank retaliation) and airport-only master toggle.

## 0.11.6 (2026-11-26)

- **Eliminated 2D / Live2D High-Frequency Jitter**: Switched crisp post-processing overlay pass to jitter-free projection matrices and aligned camera facing on `OnBeginCameraRendering`.

## 0.11.5 (2026-11-24)

- **Hardware Z-Buffer Depth Occlusion for 2D / Live2D**: Replaced broken `CopyDepth` under 40% render scale with direct native depth visibility masking + full-resolution HDR compositing; added 3D physics tumbling and slope resting when hit or thrown.

## 0.9.1 (2026-11-15)

- **Vanilla 1:1 Consumables & Quicksave Bag Persistence**: Routed feeding/healing through native `Character.FeedItem` (`GetFedItemRPC`) for full vanilla-teammate compatibility, and synced the 1-slot companion bag with `Peak.Quicksave` transactions.

## 0.9.0 (2026-11-12)

- **3D Companion TTS & Co-op ADPCM Voice Broadcast**: Added 12kHz IMA ADPCM chunked voice sync over Photon, bone-parented sacrifice wrist rings, and vanilla-accurate lantern fuel/gloom safe zones.

## 0.6.1 (2026-10-28)

- **Auto Solo/Co-op Balance Policy & 3D Terrain Scanner**: Added automatic solo vs co-op balance profiles, `C` hug thermal/regen assist with lantern synergy, and 7x7 collider terrain scanning.

## 0.5.0 (2026-10-22)

- **Built-in 3D Fish & Native Backpack Wheel**: Embedded recolorable 5-expression 3D Fish model, native radial backpack wheel, friend-feed progress ring, `Alt+C` handbook UI, and EN/ZH localization.

## 0.1.0 (2026-10-10)

- **Initial Release**: Core floating companion controller, 3D speech bubbles, offscreen scout camera, Photon sync, and local WebSocket/HTTP bridge.
