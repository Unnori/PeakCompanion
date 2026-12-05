# 美术素材、内嵌模型与版权分层声明（Assets & Art Copyright Notice）

> **权属分层总则**：本仓库内的**源代码与技术文档**遵循仓库根目录 `LICENSE`（MIT License）；安装包与文档中涉及的**内嵌 3D 伴侣模型、游戏原生内容边界、装饰性配图及画师约稿素材**独立按以下分层规则说明，不与 MIT 代码许可混为一谈。

---

## 一、Mod 内置默认 3D 模型与《PEAK》游戏原生内容边界

1. **内置默认 3D「小鱼」模型（`resources/default_fish.glb`）**：
   - 该文件作为内嵌资源打包在 `PeakCompanion.dll` 中，仅供本免费社区 Mod 在《PEAK》游戏内作为默认伴侣外观使用与学习参考；
   - 允许在非商业开源派生或二次编译中随本 Mod 一并保留并注明出处，**禁止单独提取模型资产用于商业贩卖、付费素材包分发或冒充个人原创模型**。
2. **《PEAK》游戏原版资产零再分发声明**：
   - 本仓库及 Thunderstore 发布包**不包含任何《PEAK》游戏原版 DLL、原生 3D 模型、贴图或音频文件**；
   - 默认的金色光灵抓手（`GripVisualMode = native_golden`）仅在玩家本机运行时直接引用其已正版安装的《PEAK》本地游戏网格；
   - 《PEAK》游戏名称、标识与山峰元素版权归其原开发商与发行方（Landfall / Aggro Crab 等）所有。本项目为独立非官方免费社区 Mod，与游戏官方无隶属或背书关系。

---

## 二、其余 AI 辅助生成配图与二创改造形象说明

本仓库、Thunderstore 页面与配套图床（如 `readme.sqnori.com`）中出现的装饰性配图均作如下如实声明：

1. **生成方式**：Thunderstore 图标（`thunderstore/icon.png`）与透明立绘 Hero（`https://readme.sqnori.com/hero/peak.webp`）等均为 **AI 辅助生成**（或程序化矢量生成）。
2. **非官方致敬说明**：图标与 Hero 中包含的《PEAK》字样与雪山徽章风格属于面向社区 Mod 的非官方致敬二创，相关原始品牌与游戏元素归原权利人所有。
3. **使用边界**：此类配图仅用于个人非商业开源项目文档装饰与兴趣致敬；**作者不对 AI 生成图像或公共二创元素主张独占版权**，同时请勿将其用于商业盈利、冒充官方背书或不当用途。

---

## 三、第三方开源代码致谢

- Windows 可选 Spout2 / Direct3D 11 共享贴图接收器（`src/Visual/Spout2Receiver.cs`）参考了 [CloudpunkVR](https://github.com/Phantivia/CloudpunkVR)（MIT License, Copyright (c) 2026 Phantivia）。

---

## 四、联系与反馈

如对素材权属有疑问或发现侵权行为，请通过仓库 Issue 或联系 **`@云纪`**（GitHub: [@Unnori](https://github.com/Unnori)）。

---

## English Summary

Source code in this repository is licensed under the **MIT License** (see `LICENSE`). Visual assets and game references are categorized honestly below:

1. **Embedded Default 3D Fish Model (`resources/default_fish.glb`)**:
   - Bundled strictly for non-commercial use within this free community mod; do not extract or redistribute it as a paid or commercial asset.
2. **Zero PEAK Game Asset Redistribution**:
   - **No copyrighted PEAK game assemblies, models, textures, or audio are redistributed** in this repository or its Thunderstore package. The built-in Golden Spirit Grip references the player's legally installed local game mesh at runtime only.
   - PeakCompanion is an unofficial community mod and is not affiliated with or endorsed by Landfall or Aggro Crab.
3. **Decorative Icons & Banners**:
   - `thunderstore/icon.png` and `https://readme.sqnori.com/hero/peak.webp` are AI-assisted non-official fan tributes for open-source presentation; no exclusive copyright is claimed over AI-generated art or underlying PEAK motifs.
4. **Third-Party MIT Acknowledgment**:
   - Optional Windows Spout2 / Direct3D 11 shared-texture receiver (`src/Visual/Spout2Receiver.cs`) was adapted with reference to [CloudpunkVR](https://github.com/Phantivia/CloudpunkVR) (MIT License, Copyright (c) 2026 Phantivia).
