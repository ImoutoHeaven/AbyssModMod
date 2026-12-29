# AbyssModMod

面向《ドットアビスX》（Dot Abyss X，**Unity `6000.3.8f1` + BepInEx 6 IL2CPP**）的插件项目，在早期剧情翻译基础上深度演进，涵盖完整中文化翻译、上下文 UI 译文、LLM 机翻队列、剧情视觉与体验增强、自动化重开（Auto-SL）、启动前补丁预检与原生 ABI Detour。

适用于 **Windows 平台 DMM Game Player 客户端**。

---

## 目录

- [核心功能](#核心功能)
- [安装与目录结构](#安装与目录结构)
- [快捷键与热重载](#快捷键与热重载)
- [完整配置参考](#完整配置参考)
- [Auto-SL 与 F6 目标检视器](#auto-sl-与-f6-目标检视器)
- [机翻预处理（可选）](#机翻预处理可选)
- [源码构建与单元测试](#源码构建与单元测试)
- [常见问题](#常见问题)
- [许可证与致谢](#许可证与致谢)

---

## 核心功能

### 1. 完整中文化翻译体系

- **上游扁平 MD5 清单与静态译文同步**：启动时通过 `ManifestRootURL` 拉取扁平 MD5 清单（`{ "<key>": "<md5>" }`），并从 `DictionaryCDN` 按需下载 `names.json`、`static.json`、`ui_texts.json` 与 `novels/<id>.json`；远端路径与静态缓存目录统一规范化为 BCP-47 `zh-Hans`（`cache/translations/zh-Hans/`）。对未列于清单的临时剧本启用 `60s` 重验证冷却，网络异常或离线时自动保留并回退现有本地缓存。
- **有界流式读取与可选解密**：`BoundedHttpContentReader` 对所有响应执行 `64 MiB` 流式体积上限（兼容无 `Content-Length` 的分块响应）；`TranslationCryptoHandler` 支持可选前缀标签（`ENC:`）+ Base64 + 重复 UTF-8 XOR 解密，并在透传明文响应时移除陈旧 `Content-Length` / `Content-Encoding` 头。
- **反射与表达式树 `MasterDataTranslator`**：取代旧版 `AbyssMod.master_mapping.json`，在内存中解析 `static.json` 的 `119` 张 `m_*` 表，并通过动态定位的 `MasterDataStore` 回调钩子配合主线程 `DrainPending()` 队列，在写入缓存后原地替换道具、武器、防具、设施、关卡、酒馆、技能等字符串字段。
- **高性能上下文 UI 翻译（`UiTextIndex`）**：优先 `O(1)` 精确 `transformPath` 匹配，其次按路径段数分桶并以 `ReadOnlySpan<char>` 逐段匹配 `*` 通配路径（无路径正则）；支持 `{0}`/`{1}` 占位符模板（字面锚点预检查 + `25ms` `Regex` 超时保护）；全局字面量回退仅针对无歧义且包含日文/CJK 字符的文本生效，纯 ASCII 与符号词条（如 `Lv`、`Lv.`、`×`）严格限定路径匹配。
- **OpenAI 兼容 / 本地 LLM 机翻队列**：支持 `Script`（整幕合并、严格结构校验、分批并行）与 `Sentence`（逐句高/低优先级 FIFO）双模式剧情机翻，内置占位符与富文本标签保护（`__ABYSS_TOKEN_n__`）、速率限制与失败重试；**既有 LLM 缓存（`cache/translations/other/`）与收集目录（`dump/`）完全保留，不受静态缓存切换影响**。
- **中文字体回退与 Unity 6 排版修复**：默认加载 `fonts/ttcuyuanj` 作为 TMP 字体回退；`EasyLayoutTextPatch` 仅对宽度受限的垂直 `BaseEasyLayoutGroup` 刷新 TMP `m_marginWidth` 与脏标记，避免多行技能描述被截断或产生孤立 `m_isLayoutDirty` 导致对话记录气泡变白。

### 2. 剧情视觉与视听体验增强

- **`NovelLive2DPatch` 动态马赛克移除与眼镜隐藏**：通过 `forceRenderingOff = true` 隐藏 `Mosaic*` `MeshRenderer`，并将非马赛克 `Abyss/Live2DUnlit` 材质 `renderQueue` 从 `2502` 临时恢复到 `shader.renderQueue`（渲染结束/释放时完整还原）；可选 `[General] HideNovelGlasses = true` 隐藏名称含 `glasses` 的 Live2D 组件。
- **剧情 Live2D 滚轮缩放**：按住 `Ctrl` 滚动鼠标滚轮无级调整缩放倍率（范围 `0.1`–`10.0`，步进 `0.01`），延迟自动保存至配置。
- **`NovelStageVolume` R18 场景后期滤镜开关（`F7`）**：定期定位并控制 `PostProcessVolume` 组件的 `enabled` 状态，可通过 `[General] NovelStageVolume` 或快捷键 `F7` 实时切换，卸载时还原原始状态。
- **`EnhancePatch` 网络超时下限保护**：对 `UnityWebRequest.timeout` Setter 施加工厂下限——当 `0 < timeout < 60` 时提升为 `60` 秒，同时严格保留 `0`（大 AssetBundle 无限超时）与 `>= 60` 的设置；另支持音量提醒、标题动画与语音打断（`F9`）独立开关。

### 3. 自动化重开（Auto-SL）与探针

- **普通关卡 / 灾厄（Disaster）/ 挂机探索（Idle Exploration）**：支持 `IsRare` / `Rarity` / `IsRareOrRarity` / `IsRareAndRarity`、装备类型过滤（`Weapon` / `Armor` / `Accessory`），以及精确或同族 `+` 装备 ID 目标（`NormalExactTargets`）。
- **深渊禁踏领域 Nether1（`BattleQuestType=110`）& Nether2（`BattleQuestType=111`）**：支持按层数区间的战斗 / 精英 / Boss 分层策略、最低装备 Rank 过滤（`0..7`）、装备袋类型过滤（8 种武器 + `Mail`/`Cloak`/`WorkWear`/`Accessory`）与指定物品保留白名单（`AND` / `OR`）。
- **酒馆（Tavern）首轮 Auto-SL**：仅接受 5% All 卡（`off` / `cook` / `waitress` / `drink`）。
- **结算探针与目标检视**：`BattleSessionProbe` 输出 `[F11][SettlementProbe]` 结算与补全日志（覆盖全部 `CreateStageResults` 实现）；`F6` 在关卡掉落预览装备详情中查看 MasterData ID 与推荐 `NormalExactTargets` token。

### 4. 严格下三角架构与健壮性

- **严格下三角分层**：全仓遵循 `Models`（Tier 0）→ `Logger`（Tier 0.5）→ 纯 BCL 策略/索引/协议（Tier 1）→ `Config`（Tier 1.5）→ `Services`（Tier 2）→ 独立 `Patches`（Tier 3）→ 补丁编排（Tier 3.5）→ `Core/Plugin`、`Hotkey`、`ConfigAutoReload`（Tier 4），由单元测试 `ArchitectureLayeringTests` 强制守卫零上行违例与零多文件循环依赖。
- **启动前补丁预检**：`PatchManager.Preflight()` 与 `PatchInstallPlan` 同源，校验所有补丁目标与注册完整性后再安装。
- **Windows x64 原生 ABI Detour**：对 `StartQuestAsync`、`TitleMovie`、`NovelLogAdd` 等含 `CancellationToken` 的关键接口采用原生 ABI detour，避免 Harmony IL2CPP 崩溃与 Dobby 重复 hook。
- **配置文件热重载**：每 `0.25s` 检测 `AbyssMod.cfg` 变更，连续两次读到稳定文件状态后自动调用 BepInEx `Reload()`。

---

## 安装与目录结构

### 依赖

- 已安装《ドットアビスX》DMM Game Player 客户端
- BepInEx 6 IL2CPP
- `AbyssMod.dll`、`Utility.dll`、`fonts/ttcuyuanj`

### 运行时目录结构

```text
游戏根目录/
├── ドットアビス.exe
├── BepInEx/
│   ├── config/
│   │   └── AbyssMod.cfg               # 首次启动自动生成
│   ├── LogOutput.log                  # 运行与诊断日志
│   └── plugins/AbyssMod/
│       ├── AbyssMod.dll
│       ├── Utility.dll
│       ├── fonts/
│       │   └── ttcuyuanj              # TMP 中文字体 AssetBundle
│       ├── cache/
│       │   └── translations/
│       │       ├── zh-Hans/           # 上游静态译文缓存（BCP-47 目录）
│       │       │   ├── manifest.index.json
│       │       │   ├── names.json
│       │       │   ├── static.json
│       │       │   ├── ui_texts.json
│       │       │   └── novels/
│       │       └── other/             # 本地 LLM 机翻缓存与待翻队列（保留）
│       └── dump/                      # 未翻日文原文收集目录（保留）
```

---

## 快捷键与热重载

| 快捷键 | 功能 |
| ------ | ---- |
| `F6` | 在 Normal / Idle Exploration / 活动关卡掉落预览的装备详情中，显示 MasterData ID 与推荐的 `NormalExactTargets` token |
| `F7` | 开启 / 关闭 R18 场景后期滤镜（`NovelStageVolume`），切换时弹出提示 |
| `F8` | 开启 / 关闭游戏内翻译，并刷新当前剧情文本 |
| `F9` | 开启 / 关闭剧情语音打断 |
| `F10` | 手动立即重载 `AbyssMod.cfg`（含 Live2D 缩放倍率） |
| `F11` | 开启 / 关闭 Auto-SL（关闭时在安全边界放行当前或恢复后的响应） |
| `Ctrl + 鼠标滚轮` | 无级调整剧情 Live2D 缩放倍率（`0.1`–`10.0`，步进 `0.01`，延迟自动保存） |

`AbyssMod.cfg` 同时支持**自动热重载**：在编辑器保存文件后，插件会在约 `0.25–0.5s` 内自动重载生效。Auto-SL 开关、冷却、目标与策略将在下一次响应判定时使用新值。

---

## 完整配置参考

配置文件路径：`BepInEx/config/AbyssMod.cfg`。以下默认值均与 `AbyssMod/Core/Config.cs` 源码完全一致。

### `[General]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `DynamicMosaic` | `false` | 是否启用游戏内动态马赛克（`false` 时由 `NovelLive2DPatch` 隐藏并恢复 `renderQueue`） |
| `HideNovelGlasses` | `false` | 是否在剧情 Live2D 中隐藏名称包含 `glasses` 的眼镜组件 |
| `NovelStageVolume` | `true` | 是否启用 R18 场景 `PostProcessVolume` 后期滤镜（可按 `F7` 实时切换） |
| `SoundCaution` | `false` | 是否启用进入游戏时的音量提醒弹窗 |
| `VoiceInterruption` | `false` | 剧情中播放下一段无声文本时是否中断当前角色语音 |
| `TitleMovie` | `true` | 是否开启进入游戏时的标题动画 |
| `NovelLive2DScale` | `1.0` | 剧情 Live2D 缩放倍率，允许范围 `0.1`–`10.0` |
| `BattleSessionProbe` | `false` | 战斗结算探针：记录 `[F11][SettlementProbe]` 结算 payload、掉落补全与收尾响应 |
| `BattleSessionAutoSL` | `false` | F11 Auto-SL 总开关 |
| `BattleSessionAutoSLCooldown` | `4.0` | 重投链中相邻 API 请求间的冷却秒数（须 `>= 0`） |

### `[BattleSessionAutoSL.Targets]`

#### 普通关卡 / 灾厄 / 挂机探索

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `NormalStopMode` | `IsRare` | 截止条件：`IsRare` / `Rarity` / `IsRareOrRarity` / `IsRareAndRarity` |
| `NormalMinimumRarity` | `Gold` | `NormalStopMode` 包含 `Rarity` 时的最低等级：`NoEffect(0)` / `Silver(1)` / `Purple(2)` / `Gold(3)` / `Red(4)` / `UniqueWeapon(5)` |
| `NormalContentTypes` | `Any` | 类型过滤：`Any` / `Weapon(70)` / `Armor(80)` / `Accessory(90)`，可用英文逗号组合 |
| `NormalExactTargets` | 空 | 精确或族系目标；非空时为严格 TargetOnly（忽略上方三项） |

`NormalExactTargets` 格式示例：
- `Weapon:<MasterDataId>`、`Armor:<MasterDataId>`、`Accessory:<MasterDataId>`
- 在 ID 末尾加 `+` 表示同 `group_no`、同 MasterData rarity 且 Rank 不低于锚点，例如：
  ```ini
  [BattleSessionAutoSL.Targets]
  NormalExactTargets = Armor:23010440+
  ```
- 多个目标用英文逗号分隔，任意命中即停止；请填写 **MasterData ID**（可用 `F6` 获取），不要填写 `sid` 或 `t_weapon_id`。

#### 深渊禁踏领域（Nether1 & Nether2）

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `NetherBattleStrategy` | `1-49=Off;50-*=Gold` | Nether1（`BattleQuestType=110`）普通战 / 事件 / 轮盘 / 贪欲祭坛策略 |
| `NetherMiniBossStrategy` | `1-49=Off;50-*=Gold` | Nether1 强敌（MiniBoss）策略 |
| `NetherBossStrategy` | `1-49=Off;50-99=Gold;100-*=Red` | Nether1 Boss 策略 |
| `Nether2BattleStrategy` | `1-*=Gold` | Nether2（`BattleQuestType=111`）普通战 / 事件 / 轮盘 / 贪欲祭坛策略 |
| `Nether2MiniBossStrategy` | `1-*=Gold` | Nether2 强敌（MiniBoss）策略 |
| `Nether2BossStrategy` | `1-29=Gold;30-*=Red` | Nether2 Boss 策略 |
| `NetherMinimumEquipmentRank` | `0` | Nether1 装备袋最低 Rank（`0` 停用，范围 `0..7`；非 `0` 要求 `NetherEquipmentOnly=true`） |
| `Nether2MinimumEquipmentRank` | `0` | Nether2 装备袋最低 Rank（`0` 停用，范围 `0..7`；`2104xx` 动态袋在 `<=6` 时匹配，`>=7` 或 Nether1 中 fail-closed） |
| `NetherEquipmentOnly` | `true` | 为 `true` 时仅接受 `MItems.type=91` 的装备袋与武器 BOX（如 `190049`） |
| `NetherWeaponTypes` | `Any` | 装备袋类型多选过滤：`Any` 或逗号组合 `OneHandSword`, `GreatSword`, `Fists`, `Bow`, `Gun`, `Staff`, `Grimoire`, `Pickel`, `Mail`, `Cloak`, `WorkWear`, `Accessory` |
| `NetherPreserveMode` | `AND` | `NetherPreserveItemIds` 与装备分支的组合方式：`AND` 或 `OR` |
| `NetherPreserveItemIds` | 空 | 保留物品白名单（`MItems.type=90/91`、`content_type=30/31` 的十进制 ID，逗号/分号/空白分隔） |

**策略语法**：多段用分号 `;` 分隔，每段格式 `selector=target`；同层匹配多段时**最后一段生效**；`Off` 跳过该层 SL 与所有过滤器；无效或未匹配策略会 fail-open 放行。
- `selector`：单层 `N`、闭区间 `N-M`、开放区间 `N-*`、全部 `*`、或英文逗号列表。
- `target`：`Off`、`NoEffect`、`Silver`、`Purple`、`Gold`、`Red`、`UniqueWeapon`。

常用示例（Nether1 全层刷金袋、100 层起 Boss 刷红袋，并同时保留深部调查素材）：

```ini
[BattleSessionAutoSL.Targets]
NetherBattleStrategy = *=Gold
NetherMiniBossStrategy = *=Gold
NetherBossStrategy = *=Gold;100-*=Red
NetherPreserveMode = AND
NetherPreserveItemIds = 200003,200004,200005,200006
```

常见可配置保留 ID：`200001`（Lost Signal）、`200002`（Gate Key）、`200003`（被侵蚀的齿轮）、`200004`（侵蚀方块）、`200005`（被侵蚀的宝石）、`200006`（被侵蚀的结晶）、`190049`（rank6 武器 BOX）。

### `[TavernAutoSL]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `FirstCardTarget` | `cook` | 酒馆首轮 5% All 卡自动 SL 目标：`off` / `cook` / `waitress` / `drink` |

### `[Translation]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `Enabled` | `true` | 是否开启游戏内翻译 |
| `DictionaryCDN` | `https://translation.ntr.best/dotabyss` | 远程静态字典 CDN 根地址（自动规范化为 BCP-47 语言子路径，须为合法 `http://` 或 `https://` 绝对 URI；修改后建议重启游戏或下次加载生效） |
| `ManifestRootURL` | `https://yaku.ntr.best/api/projects/dotabyss/manifest` | 远程扁平 MD5 清单端点根地址（须为合法 `http://` 或 `https://` 绝对 URI；修改后建议重启游戏或下次加载生效） |
| `Language` | `zh_Hans` | 翻译语言代码（远端 URL 与静态缓存目录自动规范化为 BCP-47 `zh-Hans`） |

> 升级提示：旧版 `[Translation]` 下的 `CDN` 键已废弃；沿用新键名 `DictionaryCDN` 与 `ManifestRootURL` 后，旧 `AbyssMod.cfg` 会自动绑定新默认值，无需手动清理。

### `[Translation.Crypto]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `Tag` | `ENC:` | 翻译文本加密前缀标签（可选） |
| `Key` | `woshitonghuadawang` | 翻译文本解密密钥（可选） |

### `[Translation.Font]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `AssetBundlePath` | `AbyssMod/fonts/ttcuyuanj` | TMP 字体 AssetBundle 路径（相对插件目录或绝对路径） |

### `[Collector]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `CollectText` | `true` | 是否收集未翻日文原文到 `dump/` 目录 |
| `ClassifyText` | `true` | 是否启用启发式分类器细分写入子类别（关闭时全部归入 `ui_misc`） |

### `[MachineTranslation]`

| 配置项 | 默认值 | 说明 |
| ------ | ------ | ---- |
| `Enabled` | `false` | 是否启用后台机翻队列 |
| `NovelMode` | `Script` | 剧情机翻模式：`Script`（整幕翻译、失败回退 `Sentence`）或 `Sentence`（逐句翻译） |
| `Engine` | `openai` | 翻译引擎：`openai`（OpenAI 兼容，默认分支，亦兼容 Ollama）、`claude`、`sugoi`、`libre` |
| `Endpoint` | `http://127.0.0.1:11434/v1/chat/completions` | 翻译 API 完整地址 |
| `Model` | `qwen2.5:3b` | LLM 模型名称（`sugoi`/`libre` 可留空） |
| `ApiKey` | 空 | API 密钥（本地 Ollama 留空；云端 OpenAI / DeepSeek / Claude 填写） |
| `TimeoutSeconds` | `90` | 单次请求超时秒数（`Script` 整幕模式有 120s 下限） |
| `llmRequestPerSecond` | `2` | 每秒最多发起的 LLM 请求数 |
| `llmRequestMaxInFlight` | `10` | 同时等待 LLM 响应的最大请求数 |
| `llmTranslatePeriod` | `30` | 待翻队列周期清理与重试间隔（秒） |
| `llmRetryCount` | `3` | 失败后的快速低优先级重试次数 |

---

## 机翻预处理（可选）

启用 `[MachineTranslation] Enabled = true` 后，插件会在后台异步翻译字典未命中的日文并缓存到 `cache/translations/other/{category}/{lang}.json`（UI 上下文缓存位于 `other/ui_texts/{lang}.contextual.v1.json`，待翻队列位于 `other/{lang}.pending.json`，剧本重试状态位于 `other/{lang}.script-retry.json`）。

### 对接本地 Ollama

```ini
[MachineTranslation]
Enabled  = true
Engine   = openai
Endpoint = http://127.0.0.1:11434/v1/chat/completions
Model    = qwen2.5:3b
ApiKey   =
```

### 对接 OpenAI 兼容云端 API（如 DeepSeek）

```ini
[MachineTranslation]
Enabled        = true
Engine         = openai
Endpoint       = https://api.deepseek.com/v1/chat/completions
Model          = deepseek-v4-flash
ApiKey         = sk-你的API密钥
TimeoutSeconds = 90
```

---

## 源码构建与单元测试

### 环境要求

- .NET SDK（插件目标框架 `net6.0`，测试项目目标框架 `net8.0`）
- 游戏客户端目录（含 `BepInEx/interop/*.dll` 与 `Utility.dll`）

### 构建插件

```bash
export ABYSS_GAME_DIR=/path/to/dotabyss_x_cl
dotnet build AbyssMod/AbyssMod.csproj -c Release
```

### 运行单元测试（无需启动游戏）

`AbyssMod.Tests` 为纯 C# xUnit 测试套件，覆盖策略解析、有界 HTTP 读取与加解密、`UiTextIndex` 匹配规则、排版策略、补丁预检，以及强制守卫严格下三角分层的 `ArchitectureLayeringTests`：

```bash
ABYSS_GAME_DIR=/path/to/dotabyss_x_cl DOTNET_ROLL_FORWARD=Major dotnet test AbyssMod.Tests/AbyssMod.Tests.csproj -c Release
```

### 仓库结构

```text
AbyssModMod/
├── AbyssMod/
│   ├── Core/         # 配置、热重载、快捷键、日志、插件组合根
│   ├── Models/       # 叶子数据模型
│   ├── Patches/      # Harmony 补丁、预检、原生 ABI Detour、NovelLive2DPatch、EasyLayoutTextPatch
│   └── Services/     # 上游静态缓存、UiTextIndex、MasterDataTranslator、机翻队列、Auto-SL 策略、NovelStageVolumeController
└── AbyssMod.Tests/   # net8.0 xUnit 单元测试（含 ArchitectureLayeringTests）
```

---

## 常见问题

- **启动时找不到补丁目标或报错**：查看 `BepInEx/LogOutput.log` 中 `PatchManager.Preflight()` 与 `[AbyssMod install]` 日志，确认游戏版本与插件版本匹配。
- **修改 `AbyssMod.cfg` 后未立即生效**：等待 `0.5s` 自动重载，或按 `F10` 手动重载；`DictionaryCDN` 与 `ManifestRootURL` 变更在重启游戏或下次重新加载译文时生效；`F11` 日志会打印当前生效的 Auto-SL 策略摘要。
- **Auto-SL 排障**：在 `BepInEx/LogOutput.log` 中搜索 `[F11][BattleAutoSL]`、`[F11][NetherAutoSL]`、`[F11][SettlementProbe]`、`[F6][EquipmentTarget]`。
- **如何隐藏控制台**：在 `BepInEx/config/BepInEx.cfg` 中将 `[Logging.Console] Enabled` 设为 `false`。

---

## 许可证与致谢

- 本项目基于 [MIT License](LICENSE) 开源。
- 致谢原作者 Jitsu 及原上游项目 [anosu/AbyssMod](https://github.com/anosu/AbyssMod) 与翻译仓库 [anosu/dotabyss-translation](https://github.com/anosu/dotabyss-translation)。
