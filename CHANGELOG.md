# 更新日志（CHANGELOG）

本文档记录 `AbyssModMod` 的主要演进与修复（基于仓库实际提交历史整理）。

## [Unreleased]

### 上游静态 CDN 切换与视觉特性移植
- **上游扁平 MD5 清单与静态译文协议切换**：将 `[Translation] CDN` 替换为 `DictionaryCDN`（默认 `https://translation.ntr.best/dotabyss`）与 `ManifestRootURL`（默认 `https://yaku.ntr.best/api/projects/dotabyss/manifest`），远端与本地静态缓存统一规范化至 BCP-47 `zh-Hans`（`cache/translations/zh-Hans/`）；支持未列于清单剧情的 `60s` 重验证冷却与离线缓存回退，完整保留 `cache/translations/other/` LLM 缓存与 `dump/` 原文收集目录。
- **有界 HTTP 读取与解密管道**：新增 Tier 1 纯 BCL `BoundedHttpContentReader`（强制 `64 MiB` 流式上限）与 `TranslationCryptoHandler`（支持前缀标签 + Base64 + 重复 XOR 解密，透传明文时移除陈旧 `Content-Length` / `Content-Encoding`）。
- **反射与表达式树 `MasterDataTranslator`**：解析 `static.json` 的 `119` 张 `m_*` 表，配合动态定位的 `MasterDataStore` 回调钩子与主线程 `DrainPending()` 队列原地翻译缓存行，取代静态嵌入映射 `AbyssMod.master_mapping.json`。
- **高性能 `UiTextIndex`**：按精确路径 `O(1)` 查找、按斜杠段数分桶并以 `ReadOnlySpan<char>` 匹配 `*` 通配路径（零路径正则），占位符模板 `{0}`/`{1}` 增加字面锚点预检查与 `25ms` `Regex` 超时保护；全局字面量回退仅针对无歧义且含日文/CJK 字符的文本生效。
- **剧情视觉与请求超时增强**：
  - 拆分新增 `NovelLive2DPatch`：通过 `forceRenderingOff` 隐藏马赛克并临时恢复 `Abyss/Live2DUnlit` 材质 `renderQueue`，集成 `Ctrl + 鼠标滚轮`（`0.1–10.0`）Live2D 缩放与 `[General] HideNovelGlasses`（默认 `false`）眼镜隐藏选项。
  - 新增 `NovelStageVolumeController` 与 `[General] NovelStageVolume`（默认 `true`），绑定快捷键 **`F7`** 切换 R18 场景 `PostProcessVolume` 后期滤镜（`F6` 保持专用于关卡预览装备目标检视器）。
  - `EnhancePatch` 新增 `UnityWebRequest.timeout` 下限保护：将 `0 < timeout < 60` 提升为 `60s`，保留 `0`（无限超时）与 `>= 60`。

### 移除与清理
- **彻底移除 `ImageReplacement`**：删除全部 `ImageReplacement*` 模型、补丁、缓存、管理器、测试与配置引用。
- **移除旧版静态映射与协议资产**：删除 `AbyssMod.master_mapping.json`、`MasterMapping.cs`、`Manifest.cs`、`UpstreamTranslationPolicy.cs`、`TranslationCrypto.cs`、`ContextualUiTextIndex.cs`、`ContextualUiTextProtocol.cs`、`MasterDataSyncProtocol.cs` 及对应旧测试文件（保留 `StaticBundleProtocol` 供 `static.json` 内存派生复用）。

### 架构重构
- **严格下三角 7 子层分层收敛**：解耦 `Models / Logger / Tier-1 纯 BCL / Config / Services / Patches / 补丁编排 / Core 组合根` 依赖方向，消除 `Services -> Patches`、`Patches -> Plugin` 与多文件循环依赖（SCC），并新增 `ArchitectureLayeringTests` 在单元测试中强制守卫。

### 修复
- **对话记录（`Popup_NovelLog`）空白气泡回归修复**：移除 `EasyLayoutTextPatch` 中未伴随顶点重建的 `SetLayoutDirty()` 调用，避免遗留 `m_isLayoutDirty = true` 导致 `TextMeshProUGUI.Cull()` 提前返回；仅在宽度受限的垂直布局组（非水平、非 `_thisSizeFitWidth`）中刷新 `m_marginWidth` 并按需触发 `SetVerticesDirty()`；`TmpTextHelper.TrySetTextDirect` 完整镜像原生 `TMP_Text.set_text(string)`（设置 `m_IsTextBackingStringDirty = false` 与 `m_inputSource = TextInputSources.TextString`）并移除 `ForceMeshUpdate`。
- **Unity `6000.3.8f1` 技能描述多行截断修复**：新增 `EasyLayoutTextPatch` 与 `EasyLayoutRefreshPolicy`，在 `BaseEasyLayoutGroup.LayoutUpdate` 前确保换行 `TextMeshProUGUI` 子节点具备有效 `m_marginWidth`；将 `TmpTextHelper` 切换为直接访问 IL2CPP 属性以消除 HarmonyX `AccessTools.Field` 启动警告。
- **UI 纯 ASCII 词条路径限定**：保持纯 ASCII `ui_texts` 仅按 transform 路径匹配，防止编队底座等级文本 `Lv` 被意外换行。
- **酒馆接口兼容**：`TavernFirstCardAutoSL` 向 `GameViewController.CreateGameData` 传递 `eventCampaignResourceModel` 参数，适配新版游戏 interop。
- **深渊策略与文档对齐**：完善 Nether1 / Nether2 / 装备盒说明，防护 `WrapExplorationResume`，修复 CJK 前缀后的 Rank token 匹配（不破坏 `prank6` 排除逻辑）。

### 文档与清理
- 使用简体中文重写 `README.md` 与 `CHANGELOG.md`，所有默认值与配置键名均与源码对齐。
- 移除已过时的 `CHANGES_FOR_UPSTREAM.md` 与 `abyssmod_changes.patch`。

---

## 近期重要演进（2026 年中后期）

### 深渊 Nether1 / Nether2 与 Auto-SL 体系完善
- 拆分 `Nether1`（`BattleQuestType=110`）与 `Nether2`（`BattleQuestType=111`）作用域，补齐轮盘 / 贪欲祭坛分类、护甲/饰品与武器类型过滤、`NetherMinimumEquipmentRank` / `Nether2MinimumEquipmentRank`（`0..7`）、`190049` 武器 BOX 与 `type=91` 保留物品穿透评估，并补全对应单元测试。
- 为 Normal / Disaster / Idle Exploration 新增精确装备 ID 目标与同族 `+` 目标（`NormalExactTargets`）、稀有度/类型筛选、分支可达掉落判定与结算补全。
- 新增 `F6` 关卡预览装备目标检视器（支持活动关卡预览）。
- 新增酒馆首轮 5% All 卡 Auto-SL（`[TavernAutoSL] FirstCardTarget`）。
- 结算探针 `[F11][SettlementProbe]` 覆盖全部 `CreateStageResults` 实现（含 Mining）；收窄 `BattleSessionProbe` 含义，移除未安装的旧 HTTP 探针。

### 原生 ABI Detour 与启动前预检
- 新增 `PatchManager.Preflight()` 启动前预检，使 `PatchInstallPlan` 成为校验与安装的唯一来源。
- 将 `StartQuestAsync`、`TitleMovie`、`NovelLogAdd` 等含 `CancellationToken` 的关键接口迁移至 Windows x64 原生 ABI detour，并发布 AppDomain post-observer 避免 Dobby 重复 hook。

### 翻译与机翻
- 新增剧本级机翻模式（`NovelMode=Script`）：合并窗口收集完整剧本、按批并行请求、严格校验结构与格式 token，失败自动持久化重试状态并回退 `Sentence`。
- 修复 OpenAI 流式缓冲与 `{data:{choices}}` 代理包装响应解析，解耦 LLM 回退与远程翻译仓库。
- 新增剧情背景与 UI 图像替换（已在 `[Unreleased]` 中完整移除）。
- 新增剧情 Live2D 滚轮缩放与 `ConfigAutoReload` 自动热重载。
- 新增 `AbyssMod.Tests`（`net8.0` xUnit 纯 C# 单元测试套件）。

---

## [1.2.0] - 2026-06-23

- **MasterData 全量接线**：`master_mapping.json` 扩展至 128 张可翻译表（`dict_types` 129 项含 `names`/`ui_texts`），在写入缓存前原地替换 `MItems`、`MWeapons`、`MBuildings`、`MDungeons`、`MEnemies` 等表字段。

---

## [1.1.0] - [1.1.3] - 2026-06-26

- 移植 `MasterDataTranslationPatch` + `master_mapping.json` 与 `m_*` 扁平 CDN 载入。
- 新增 `UiTextTranslator` 与 `OnEnable` 静态 prefab UI 精准翻译，修复 `Texts` 合并优先级使 `m_*` 权威层不被 add-on 覆盖。
- 修复 `master_mapping.json` 嵌入资源名及 `cache/translations/manifest/` 目录创建问题；在 Unity 6000 / IL2CPP 下为 `TMP_Text` 增加属性写入回退。

---

## [1.0.5] - [1.0.8] - 2026-06-21

- 移除导致 IL2CPP 栈溢出的 `TMP_Text.SetText` Harmony hook，改为仅拦截 `set_text` 并在 `Hotkey.Update` 节流扫描可见文本。
- 新增 `TextTranslator`、`TextCollector`、`TextClassifier`、`AbilityTextMatcher`、`TemplateTextMatcher` 与 `MachineTranslator` 事件队列框架（支持 `openai` / `claude` / `sugoi` / `libre`）。
- 统一 `cache/translations/` 目录结构，支持 `add-on/` 本地覆盖与 `other/` 机翻缓存分离及 `PruneGraduatedKeys` 自动清理。
- `GameDir` 改为优先读取 `ABYSS_GAME_DIR` 环境变量。

---

## [1.0.4] 及更早

- 基于原上游项目 [anosu/AbyssMod](https://github.com/anosu/AbyssMod)，提供基础剧情翻译（`novels/`）、角色名（`names/`）、标题（`titles/`）、技能（`ability_descriptions/`）与 CDN 同步框架。
