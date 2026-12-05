<p align="center">
  <img src="https://readme.sqnori.com/hero/peak.webp" width="160" alt="PeakCompanion Hero" />
</p>

<h1 align="center">PeakCompanion — 3D Climbing Companion for PEAK</h1>

<p align="center">
  A playful floating 3D companion right inside <strong>PEAK</strong> — playable <strong>100% standalone out of the box</strong> with a 5-expression recolorable 3D Fish, 1-slot backpack wheel, offline auto-aid, and once-per-run rescues. Optionally link to <a href="https://coo.palailab.org/"><strong>Coopanion</strong></a> for AI aerial scouting, local voice chat, and ledge helping hands.
</p>

<p align="center">
  <strong>English</strong> | <a href="#简体中文">简体中文</a>
</p>

<p align="center">
  <img src="https://readme.sqnori.com/svg/badge?label=PEAK&amp;value=v0.12.3&amp;tone=lavender&amp;mode=dark" alt="PEAK v0.12.3" />
  <img src="https://readme.sqnori.com/svg/badge?label=Mode&amp;value=Standalone%20%2B%20Coopanion%20AI&amp;tone=sakura&amp;mode=dark" alt="Standalone + Coopanion AI" />
  <img src="https://readme.sqnori.com/svg/badge?label=BepInEx&amp;value=5.x%20%7C%20Unity%206&amp;tone=mint&amp;mode=dark" alt="BepInEx 5.x | Unity 6" />
  <img src="https://readme.sqnori.com/svg/badge?label=License&amp;value=MIT&amp;tone=sky&amp;mode=dark" alt="License MIT" />
</p>

---

<!-- UNNORI-GALLERY:START -->
<p align="center">
  <img src="https://img.sqnori.com/readme/screenshots/peak/01-cover-en.webp" width="840" alt="PEAK Companion Cover" />
</p>

## 🎮 Live Gameplay Showcase

| Shoulder Follow, Hug (`C`) & Throw | 1-Slot Companion Bag & Item Deploy |
| :---: | :---: |
| <img src="https://img.sqnori.com/readme/screenshots/peak/02-follow-and-hug.webp" width="410" alt="Follow and Hug" /><br /><sub>Smooth shoulder follow, screen-corner hug (`C`), and charged glide throw</sub> | <img src="https://img.sqnori.com/readme/screenshots/peak/03-bag-and-item-deploy.webp" width="410" alt="Bag and Item Deploy" /><br /><sub>Store gear in the native 1-slot bag wheel and deploy chains, ropes, or pitons</sub> |

| AI Aerial Route Scouting (Optional AI) | Voice Wake & Cliff Ledge Helping Hand (Optional AI) |
| :---: | :---: |
| <img src="https://img.sqnori.com/readme/screenshots/peak/04-ai-route-scouting.webp" width="410" alt="AI Route Scouting" /><br /><sub>Scouts ahead along cliff paths with 3D speech bubbles</sub> | <img src="https://img.sqnori.com/readme/screenshots/peak/05-voice-and-helping-hand.webp" width="410" alt="Voice and Helping Hand" /><br /><sub>Speak naturally to summon your companion and grab a helping hand on ledges</sub> |
<!-- UNNORI-GALLERY:END -->

---

## ✨ What You Can Do In-Game

PeakCompanion is built so **every PEAK player can install and enjoy it immediately**—zero API keys, servers, or external apps needed. When you want full AI vision, voice chat, and climbing teamwork, pair it locally with **[Coopanion](https://coo.palailab.org/)** (`cortico-world-peak`).

| Feature | Standalone Mod Only | + Coopanion AI |
| :--- | :---: | :---: |
| Built-in **5-expression recolorable 3D Fish** + custom `.glb` / 2D PNG / Live2D (Spout2) | ✅ | ✅ |
| Shoulder follow, screen-corner hug (`C`), charged throw & middle-click Ping Fly | ✅ | ✅ |
| **1-slot Companion Bag** (food, heals, rope, piton, vine, magic bean, shelf shroom, lanterns) | ✅ | ✅ |
| Zero-waste offline auto-aid (food, heals, cactus/tick plucking, auto-lantern, double-ping deploy) | ✅ | ✅ |
| Two **once-per-run narrative rescues** (Golden Spirit Grip & Sacrifice Revive) | ✅ Auto | ✅ AI chooses |
| Multiplayer co-op sync (`Photon EventCode 189`, compatible with unmodded teammates) | ✅ | ✅ |
| Real-time AI conversation, **3D spatial TTS voice** & co-op voice broadcast | — | ✅ |
| Aerial cliff **scouting (`peak_scout`)** & zero-cost 7x7 collider terrain pathfinding | — | ✅ |
| Everyday **Ledge Helping Hand** (`lend_hand` / `escort_climb`) & trap unsticking | — | ✅ |
| Zero-config local FunASR voice STT + 40-player lobby distance guardrails | — | ✅ |

### Four Hot-Swappable Visual Modes (`Alt + C`)
1. **`placeholder` (Default)**: Built-in 3D Fish with 5 expression blendshapes (`happy / worried / surprised / thinking / excited`), swim motion, and selective scout-skin recoloring that preserves the white belly, scallop hat, and gold trim.
2. **`billboard`**: Load transparent 2D PNG expression sprites via the in-game file picker.
3. **`glb`**: Load any non-Draco glTF 2.0 `.glb` model with optional blendshapes and auto cutscene sizing.
4. **`live2d_spout2` (Windows DX11)**: Zero-native-DLL Spout2 receiver for **VTube Studio** transparent output, complete with PEAK-styled parchment portrait speech cards (can also mix 3D Fish body + Live2D portrait in bubbles).

---

## 🚀 Quick Install & Controls

### 30-Second Install
1. Install **`BepInExPack_PEAK`** via **r2modman**, **Gale**, or **Thunderstore Mod Manager**.
2. Install **`PeakCompanion`** (one click in mod manager, or extract `plugins/PeakCompanion.dll` into `BepInEx/plugins/PeakCompanion/`).
3. Launch **PEAK** — your 3D Fish companion spawns right beside you!

### Controls (All Rebindable in `Alt + C`)
- **`Alt + C`** — Open the 4-tab Scout Handbook UI (**General & Play**, **Appearance**, **Voice & Co-op**, **Offline & Link**). Shows an unobtrusive Coopanion setup tip while offline that disappears automatically once connected.
- **`C` (Tap while floating)** — Hug / attach companion to your screen corner (shared bag item passives apply while hugged; teammates see it clinging beside your face).
- **`C` (Tap while attached)** — Release gently back to shoulder follow.
- **`C` (Hold while attached)** — Charge and throw your companion (glides back after landing).
- **`C` (Hold while looking at companion)** — Open or swap items in the **1-slot Companion Bag** using PEAK's native backpack wheel & friend-feed ring.
- **Middle Mouse (Ping)** — Companion flies over to inspect your pinged spot; in Standalone Mode, **double-pinging** deploys or uses the bagged item right there.
- **`Mouse5` (Optional, AI Mode)** — **Push-to-Wake** hotkey to speak directly without wake words (tap quickly after speaking to push buffered speech immediately).

---

## 🤖 Optional AI Mode (+ Coopanion)

Want your companion to actually look at cliffs, talk back in 3D voice, guide you up routes, and decide rescues on its own?

1. Install **[Coopanion](https://coo.palailab.org/)** (or self-host open-source [Cortico](https://github.com/Pal-AI-Lab/Cortico)).
2. Open **`World extensions → Extension market`**, install and enable **`cortico-world-peak`**.
3. Launch PEAK — it connects automatically over loopback `ws://127.0.0.1:18765/peak`:
   - **Zero-Config Local Voice**: Automatically reuses Coopanion's SenseVoiceSmall ASR model read-only for solo and co-op speech recognition without cloud STT fees.
   - **40-Player Lobby Guardrails**: Respects PEAK's native distance attenuation and mute state (`50m` default teammate cutoff to avoid 60m valley echo; tracks nearest `6` active teammates with `3m` hysteresis).
   - **8 Native AI Tools**: `peak_status`, `peak_say`, `peak_move`, `peak_terrain_scan`, `peak_scout`, `peak_item`, `peak_rescue`, and `peak_prank_throw`.

---

## ⚖️ Balance Numbers, Co-op Safety & Technical Details

To keep the main page uncluttered and focused on gameplay, full numerical tables and developer notes are tucked neatly below.

<details>
<summary>📊 Balance Profiles, Hug Assist Tiers & Helping Hand Quotas</summary>

### 1. Balance Profiles (`BalanceMode`, default `auto`)
- **`auto` (Recommended)**: Uses `solo_partner` in 1-player runs and automatically switches to `coop_balanced` whenever `playerCount > 1`.
- **`solo_partner` (Solo Partner)**: Unlimited hand-placed reach, auto glider deploy from bag, offline auto-aid allowed, terrain tools allowed, **`8s`** Sacrifice Revive invincibility.
- **`coop_balanced` (Co-op Balanced)**: Hand-placed items (rope spools, pitons, constructables, flares) clamped within **`3.5m–8.0m`** (default **`5.5m`**), auto glider deploy and offline auto-aid off, rescue hooks only assist teammates or pull toward a climbed-up teammate, **`5s`** Sacrifice Revive invincibility.
- **`banter_companion` (Pure Banter)**: Disables terrain tools and climbing helping hand (`5s` sacrifice invincibility).

### 2. Hug Assist Tiers (`HugAssistTier`, default `balanced`)
Holding your companion (`C`) shares passives from its 1-slot bag and applies gentle relief anchored against PEAK's vanilla **`0.50%/s`** night cold rate:

| Tier | Cold Relief | Hot Relief | Drowsy Relief (Mist) | Grounded Stamina Regen | Lantern Boost | Shared Bag Weight |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **`vanilla`** | `0%/s` | `0%/s` | `0%/s` | `+0%` | `1.00x` | `100%` |
| **`balanced`** (Default) | `0.36%/s` | `0.55%/s` | `0.35%/s` (`0.18%/s`) | `+10%` | `1.12x` | `88%` |
| **`casual`** | `1.20%/s` | `1.50%/s` | `0.75%/s` (`0.35%/s`) | `+20%` | `1.25x` | `75%` |

### 3. Climbing Helping Hand & Co-op Yielding (`HelpingHandTier` & `CoopHelpingHandMode`)
Quotas reset cleanly at each newly lit campfire:

| Tier | Solo Quota / Cooldown | Solo Escort Cap | Co-op `stranded` Quota / CD | Pull Reach / Force / Duration |
| :--- | :---: | :---: | :---: | :---: |
| **`strict`** | `2` / campfire, `40s` CD | `1` use / `75s` | `1` / campfire, `60s` CD | Solo `3.6m / 65 / 2.4s` |
| **`balanced`** (Default) | `4` / campfire, `25s` CD | `2` uses / `90s` | `2` / campfire, `45s` CD | Co-op `3.4m / 58 / 2.2s` |
| **`relaxed`** | Unlimited, `15s` CD | `3` uses / `90s` | `4` / campfire, `25s` CD | Trap unstick: free (`15s` / `25s` CD) |

- **`CoopHelpingHandMode` (default `stranded`)**: Only activates when **no conscious living teammate is within `20m`** (configurable `10–35m`; `+5m` extra if a teammate is reaching out), and trap unstick yields whenever a teammate is within `10m`. Also supports **`trap_only`** and **`off`**.

### 4. Two Once-Per-Run Narrative Rescues
1. **Golden Spirit Grip (`native_golden`)**: Reuses PEAK's native hand mesh with dual-layer warm golden spirit shading. Triggers only on physics-verified lethal fall height when stamina is nearly depleted, locking into a 4-stage weathered grip.
2. **Sacrifice Revive**: On confirmed true death (or final death-timer deadline, respecting hold-`E` give-up), cleanses all afflictions including Curse and Petrify, grants native invincibility + dual-wrist covenant ring, and merges the companion until the next campfire.

</details>

<details>
<summary>🛡️ Multiplayer Sync, Privacy & Building From Source</summary>

- **Vanilla-Friendly Co-op**: Uses Photon `RaiseEvent` (default `EventCode 189`) without adding custom `[PunRPC]` calls or breaking unmodded lobbies. Host-authoritative `MasterItemRelay` prevents item duplication and client rope drift when the host runs PeakCompanion.
- **Strict Privacy & Security**: Bridge listens strictly on `127.0.0.1:18765` (with optional bearer token), zero telemetry, zero author servers. Teammate voice stays dormant unless enabled while connected, and is always tagged read-only (`origin: 'external'`).
- **Build From Source (Developers)**:
  1. Copy `LocalPaths.props.example` to `LocalPaths.props` and set `PeakGameDir` / `BepInExCoreDir`.
  2. Run `dotnet build PeakCompanion.csproj -c Release`.
  3. Run `.\scripts\pack-thunderstore.ps1` to output the ready-to-import Thunderstore `.zip`.

</details>

<details>
<summary>🧰 Credits & Licenses</summary>

- **Source Code**: **MIT License** (see bundled `LICENSE`).
- **Open-Source Acknowledgment**: Optional Windows Spout2 / D3D11 shared-texture receiver (`Spout2Receiver.cs`) adapted with reference to [CloudpunkVR](https://github.com/Phantivia/CloudpunkVR) (MIT License, Copyright (c) 2026 Phantivia).
- **Assets & Disclaimer**: See bundled `ASSETS_LICENSE.md`. No copyrighted PEAK game files are redistributed. PeakCompanion is an unofficial free community mod not affiliated with Landfall or Aggro Crab.

</details>

---

<a id="简体中文"></a>

# 简体中文

面向 **《PEAK》** 的 3D 联机悬浮伴侣 Mod：**零门槛单装即玩**（内置 5 表情可换色 3D 小鱼、1 格原生背包轮盘、离线零浪费自动照料与每局限 1 次双叙事兜底）；亦可本机直连 **[Coopanion](https://coo.palailab.org/)**（`cortico-world-peak`），解锁 AI 地形探路、免配置本地语音聊天、3D 发声与攀爬「拉一把」。

## ✨ 游戏内核心玩法

| 功能 | 离线独立模式（仅装本 Mod） | 完整 AI 模式（+ Coopanion） |
| :--- | :---: | :---: |
| 内置 **5 表情可换色 3D 小鱼** + 自定义 `.glb` / 2D PNG / Live2D (Spout2) | ✅ | ✅ |
| 缓变跟随、按 `C` 贴贴、蓄力抛飞与中键标点飞行 | ✅ | ✅ |
| 原生 **1 格伴侣背包**（食物、医疗、绳索、岩钉、藤蔓、魔豆、架子菇、提灯） | ✅ | ✅ |
| 离线零浪费自动照料（喂食/急救/拔刺拔仙人球/暗处提灯/双标部署道具） | ✅ | ✅ |
| 每局限 1 次**双叙事兜底**（高空金色光灵抓手与真死牺牲复活至下处篝火） | ✅ 自动 | ✅ AI 自主抉择 |
| Photon 联机同步（`EventCode 189`，兼容未装 Mod 队友） | ✅ | ✅ |
| 实时 AI 对话、**3D 空间 TTS 语音**与 12kHz ADPCM 联机广播 | — | ✅ |
| 高空全景**探路 (`peak_scout`)** 与零图费 7x7 碰撞地形带路 | — | ✅ |
| 日常攀爬**「拉一把」** (`lend_hand` / `escort_climb`) 与拽脱困 | — | ✅ |
| 复用 Coopanion 本地 FunASR 多人并发听写 + 40 人大房防爆护栏 | — | ✅ |

## 🚀 快速安装与按键说明

1. 在 **r2modman / Gale / Thunderstore Mod Manager** 中安装前置 **`BepInExPack_PEAK`** 与 **`PeakCompanion`**。
2. 启动《PEAK》即可看到 3D 小鱼伴侣随行。
3. **默认按键（均可在 `Alt + C` 改键）**：
   - **`Alt + C`**：打开 4 页童子军手册（常规与玩法、外观与素材、语音与联机、离线与连接）；离线状态顶部附轻量引导，连上 Coopanion 后自动隐藏。
   - **`C`**：悬浮时短按贴屏贴贴（共享背包被动）；贴屏短按放下；贴屏长按蓄力抛飞；对准小鱼长按打开 1 格原生背包轮盘。
   - **鼠标中键**：标点令小鱼飞往探查；离线模式下**连续双标**直接部署或使用背包内道具。
   - **`Mouse5`（AI 模式可选）**：按住直推唤醒热键（跳过唤醒词直接说话；刚说完未唤醒时轻按一下立即补推缓存）。

## 🤖 解锁完整 AI 模式（可选）

1. 下载安装 **[Coopanion](https://coo.palailab.org/)**（或自托管开源 [Cortico](https://github.com/Pal-AI-Lab/Cortico)）。
2. 在 **`World 扩展 → 扩展市场`** 安装并启用 **`cortico-world-peak`**。
3. 启动游戏后自动连接 `ws://127.0.0.1:18765/peak`，免配置只读复用本地 SenseVoice 语音模型，同时具备 `50m` 距离截断与最近 `6` 位队友追踪护栏。

## ⚖️ 详细平衡数值、隐私边界与致谢（折叠展开）

<details>
<summary>📊 展开查看：三档平衡模式、贴贴增益、拉一把配额与双兜底详情</summary>

1. **平衡模式（`BalanceMode`，默认 `auto`）**：单人自动启用 `solo_partner`（完整搭档、牺牲无敌 `8s`）；多人自动切至 `coop_balanced`（手放类道具限手边 `3.5–8.0m` 默认 `5.5m`、关闭自动开伞与离线自动急救、牺牲无敌 `5s`）；另有 `banter_companion` 纯伴游模式。
2. **贴贴强度（`HugAssistTier`，默认 `balanced`）**：以《PEAK》原版夜寒 `0.50%/s` 为基准，`balanced` 提供 `0.36%/s` 缓寒、`0.55%/s` 散热、`0.35%/s`（迷雾 `0.18%/s`）醒神、`+10%` 地面回气、`1.12x` 提灯协同与 `88%` 共享负重（`vanilla` 为 `0` 增益；`casual` 为高减负）。
3. **日常攀爬「拉一把」（`HelpingHandTier` / `CoopHelpingHandMode`）**：随新篝火重置配额，`balanced` 默认单人 `4` 次/篝火（`25s` 冷却、`3.6m / 拉力 65 / 2.4s`）；多人默认 `stranded`（仅 `20m` 内无清醒队友时才允许拉，`2` 次/篝火、`45s` 冷却，脱困在 `10m` 内礼让队友）。

</details>

<details>
<summary>🛡️ 展开查看：隐私安全、联机同步与开源致谢</summary>

- **联机与隐私**：桥接严格锁定本机 `127.0.0.1:18765`，零遥测、零作者服务端；联机队友语音始终标记为只读外部参考；房主装有本 Mod 时自动启用 `MasterItemRelay` 防刷物与防绳索错位，野房自动降级兼容。
- **许可与致谢**：源代码遵循 **MIT 协议**（见 `LICENSE`），素材权属与游戏原生资产零再分发声明见 `ASSETS_LICENSE.md`；Spout2 接收器参考了 [CloudpunkVR](https://github.com/Phantivia/CloudpunkVR)（MIT, Phantivia）。本 Mod 为非官方免费社区作品，与 Landfall / Aggro Crab 无隶属关系。

</details>
