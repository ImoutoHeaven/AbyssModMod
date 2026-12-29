using AbyssMod.Services;
using BepInEx.Configuration;
using Utility.Toast;

namespace AbyssMod
{
    /// <summary>
    /// 全局配置管理器。
    /// 负责初始化所有配置项并绑定事件监听。
    /// </summary>
    public static class Config
    {
        private const string AutoSLStopModeHelp =
            "StopMode 可选值（判定开战响应 stage_detail.drops）：\n"
            + "- IsRare：仅接受 is_rare_drop=true；不检查 rarity_level。\n"
            + "- Rarity：接受 rarity_level >= 对应 MinimumRarity；不要求 is_rare_drop。\n"
            + "- IsRareOrRarity：上述任一条件成立即停止。\n"
            + "- IsRareAndRarity：上述两个条件同时成立才停止。";

        private const string AutoSLRarityHelp =
            "Rarity/MinimumRarity 等级：\n"
            + "- NoEffect=0\n"
            + "- Silver=1\n"
            + "- Purple=2\n"
            + "- Gold=3\n"
            + "- Red=4\n"
            + "- UniqueWeapon=5";

#if DEBUG
        #region Debug
        public static ConfigEntry<bool> Offline;
        public static ConfigEntry<string> OfflineAPI;
        public static bool OfflineStartup;
        #endregion
#endif

        #region General
        public static ConfigEntry<bool> DynamicMosaic;
        public static ConfigEntry<bool> HideNovelGlasses;
        public static ConfigEntry<bool> NovelStageVolume;
        public static ConfigEntry<bool> SoundCaution;
        public static ConfigEntry<bool> VoiceInterruption;
        public static ConfigEntry<bool> TitleMovie;
        public static ConfigEntry<float> NovelLive2DScale;
        public static ConfigEntry<bool> BattleSessionProbe;
        public static ConfigEntry<bool> BattleSessionAutoSL;
        public static ConfigEntry<float> BattleSessionAutoSLCooldown;
        public static ConfigEntry<BattleSessionAutoSLStopMode> BattleSessionAutoSLNormalStopMode;
        public static ConfigEntry<BattleSessionDropRarity> BattleSessionAutoSLNormalMinimumRarity;
        public static ConfigEntry<BattleSessionNormalContentTypeFilter> BattleSessionAutoSLNormalContentTypes;
        public static ConfigEntry<string> BattleSessionAutoSLNormalExactTargets;
        public static ConfigEntry<string> BattleSessionAutoSLNetherBattleStrategy;
        public static ConfigEntry<string> BattleSessionAutoSLNetherMiniBossStrategy;
        public static ConfigEntry<string> BattleSessionAutoSLNetherBossStrategy;
        public static ConfigEntry<string> BattleSessionAutoSLNether2BattleStrategy;
        public static ConfigEntry<string> BattleSessionAutoSLNether2MiniBossStrategy;
        public static ConfigEntry<string> BattleSessionAutoSLNether2BossStrategy;
        public static ConfigEntry<int> BattleSessionAutoSLNetherMinimumEquipmentRank;
        public static ConfigEntry<int> BattleSessionAutoSLNether2MinimumEquipmentRank;
        public static ConfigEntry<bool> BattleSessionAutoSLNetherEquipmentOnly;
        public static ConfigEntry<NetherWeaponTypeFilter> BattleSessionAutoSLNetherWeaponTypes;
        public static ConfigEntry<NetherPreserveMode> BattleSessionAutoSLNetherPreserveMode;
        public static ConfigEntry<string> BattleSessionAutoSLNetherPreserveItemIds;
        public static ConfigEntry<string> TavernAutoSLFirstCardTarget;
        #endregion

        #region Translation
        public static ConfigEntry<bool> Translation;
        public static ConfigEntry<string> DictionaryCDN;
        public static ConfigEntry<string> ManifestRootURL;
        public static ConfigEntry<string> TranslationLanguage;
        public static ConfigEntry<string> TranslationCryptoTag;
        public static ConfigEntry<string> TranslationCryptoKey;
        #endregion

        #region Font
        public static ConfigEntry<string> FontBundlePath;
        #endregion

        #region Collector
        public static ConfigEntry<string> MTApiKey;
        public static ConfigEntry<bool> CollectText;
        public static ConfigEntry<bool> ClassifyText;
        #endregion

        #region MachineTranslation
        public static ConfigEntry<bool> MTEnabled;
        public static ConfigEntry<NovelMachineTranslationMode> MTNovelMode;
        public static ConfigEntry<string> MTEngine;
        public static ConfigEntry<string> MTEndpoint;
        public static ConfigEntry<string> MTModel;
        public static ConfigEntry<int> MTTimeout;
        public static ConfigEntry<int> MTRequestPerSecond;
        public static ConfigEntry<int> MTRequestMaxInFlight;
        public static ConfigEntry<int> MTTranslatePeriod;
        public static ConfigEntry<int> MTRetryCount;
        #endregion

        /// <summary>
        /// 初始化配置系统。
        /// </summary>
        public static void Initialize(ConfigFile configFile)
        {
            BindAllEntries(configFile);
            ValidateTranslationUrls();
            BindSettingChangedLog(configFile);
        }

        private static void ValidateTranslationUrls()
        {
            string normalizedDict = TranslationPaths.NormalizeHttpBaseUrl(
                DictionaryCDN.Value,
                TranslationPaths.DefaultDictionaryCdn,
                out bool dictFallback
            );
            if (dictFallback)
            {
                Logger.Warn(
                    $"[Config] Invalid [Translation] DictionaryCDN='{DictionaryCDN.Value}'; "
                        + $"falling back to '{normalizedDict}'"
                );
                DictionaryCDN.Value = normalizedDict;
            }
            else if (!string.Equals(DictionaryCDN.Value, normalizedDict, System.StringComparison.Ordinal))
            {
                DictionaryCDN.Value = normalizedDict;
            }

            string normalizedManifest = TranslationPaths.NormalizeHttpBaseUrl(
                ManifestRootURL.Value,
                TranslationPaths.DefaultManifestRootUrl,
                out bool manifestFallback
            );
            if (manifestFallback)
            {
                Logger.Warn(
                    $"[Config] Invalid [Translation] ManifestRootURL='{ManifestRootURL.Value}'; "
                        + $"falling back to '{normalizedManifest}'"
                );
                ManifestRootURL.Value = normalizedManifest;
            }
            else if (
                !string.Equals(ManifestRootURL.Value, normalizedManifest, System.StringComparison.Ordinal)
            )
            {
                ManifestRootURL.Value = normalizedManifest;
            }
        }

        private static void BindAllEntries(ConfigFile configFile)
        {
#if DEBUG
            #region Debug
            Offline = configFile.Bind(
                "Debug.Offline",
                "Enabled",
                false,
                "API localization for debug"
            );
            OfflineAPI = configFile.Bind(
                "Debug.Offline",
                "CDN",
                "http://localhost:33333/abyss/",
                "CDN for debug"
            );
            #endregion
#endif

            #region General
            DynamicMosaic = configFile.Bind(
                "General",
                "DynamicMosaic",
                false,
                "是否启用游戏内动态马赛克"
            );
            HideNovelGlasses = configFile.Bind(
                "General",
                "HideNovelGlasses",
                false,
                "是否隐藏剧情立绘中的眼镜"
            );
            NovelStageVolume = configFile.Bind(
                "General",
                "NovelStageVolume",
                true,
                "是否启用剧情舞台后处理滤镜（F7 切换）"
            );
            SoundCaution = configFile.Bind(
                "General",
                "SoundCaution",
                false,
                "是否启用进入游戏时的音量提醒弹窗"
            );
            VoiceInterruption = configFile.Bind(
                "General",
                "VoiceInterruption",
                false,
                "剧情中播放下一段无声文本时是否中断当前角色语音"
            );
            TitleMovie = configFile.Bind(
                "General",
                "TitleMovie",
                true,
                "是否开启进入游戏时的标题动画"
            );
            NovelLive2DScale = configFile.Bind(
                "General",
                "NovelLive2DScale",
                1.0f,
                new ConfigDescription(
                    "剧情 Live2D 的缩放倍率；按住 Ctrl 滚动鼠标滚轮调整",
                    new AcceptableValueRange<float>(
                        NovelLive2DScaleState.Minimum,
                        NovelLive2DScaleState.Maximum
                    )
                )
            );
            BattleSessionProbe = configFile.Bind(
                "General",
                "BattleSessionProbe",
                false,
                "战斗结算探针：记录结算 payload、掉落补全与收尾响应，不需开启 Auto-SL"
            );
            BattleSessionAutoSL = configFile.Bind(
                "General",
                "BattleSessionAutoSL",
                false,
                "F11 自动刷目标掉落：在 normal/Nether 战斗模型初始化前持续重投"
            );
            BattleSessionAutoSLCooldown = configFile.Bind(
                "General",
                "BattleSessionAutoSLCooldown",
                4.0f,
                "自动重投间隔（秒），必须大于或等于 0"
            );
            BattleSessionAutoSLNormalStopMode = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NormalStopMode",
                BattleSessionAutoSLStopMode.IsRare,
                "Normal/Disaster 截止条件。默认 IsRare，保持旧版行为。\n"
                    + AutoSLStopModeHelp
            );
            BattleSessionAutoSLNormalMinimumRarity = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NormalMinimumRarity",
                BattleSessionDropRarity.Gold,
                "NormalStopMode 包含 Rarity 时使用的最低 rarity_level；IsRare 模式会忽略本项。\n"
                    + AutoSLRarityHelp
            );
            BattleSessionAutoSLNormalContentTypes = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NormalContentTypes",
                BattleSessionNormalContentTypeFilter.Any,
                "Normal/Disaster 截止目标的 content_type 过滤器；在 StopMode 命中后再应用。\n"
                    + "- Any（默认）：不指定类型，保持旧行为；材料、武器、护甲等均可命中。\n"
                    + "- Weapon：只接受武器，游戏 content_type=70。\n"
                    + "- Armor：只接受护甲，游戏 content_type=80。\n"
                    + "- Accessory：只接受护符/饰品，游戏 content_type=90。\n"
                    + "可用英文逗号组合任意类型，例如 Weapon, Armor 或 Weapon, Accessory。\n"
                    + "注意：枚举内部的 1/2/4 是组合掩码，不是游戏 content_type；建议在 cfg 中填写名称。\n"
                    + "非法值会 accept-error 并放行当前响应，避免无限重投。"
            );
            BattleSessionAutoSLNormalExactTargets = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NormalExactTargets",
                string.Empty,
                "Normal/Disaster 精确或族系掉落目标（默认空，空值保持旧 StopMode/Rarity/ContentTypes 行为）。\n"
                    + "精确格式：Weapon:<MasterDataId>, Armor:<MasterDataId>, Accessory:<MasterDataId>。\n"
                    + "在 ID 后加 + 表示同族且不低于预览 Rank，例如 Armor:23010440+ 会接受同 group_no、同 MasterData rarity、Rank>=4 的防具。\n"
                    + "多个目标用英文逗号分隔，精确与 + 族系目标可混用，任意一个命中即停止。\n"
                    + "非空时为严格 TargetOnly：旧 rarity/is_rare/content-type 条件不会扩大或否决结果。\n"
                    + "在支持的关卡掉落预览里点开装备详情并按 F6，可查看推荐的 + token 以及当前 MasterData 解析出的同族 Rank/ID。\n"
                    + "这里填写的是武器/防具/饰品 MasterData ID，不是每次掉落的 sid，也不是已持有装备的 t_weapon_id/t_armor_id/t_accessory_id。\n"
                    + "任意非法项、族系锚点或实际装备无法从 MasterData 解析时会 fail-open：放行当前响应并记录错误，避免无限重投。"
            );
            BattleSessionAutoSLNetherBattleStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherBattleStrategy",
                NetherStrategyDefaults.Battle,
                "Floor-aware strategy grammar: selector=target; selectors support N, N-M, N-*, *, and comma lists. "
                    + "Targets: Off, NoEffect, Silver, Purple, Gold, Red, UniqueWeapon. Ranges are inclusive and the last matching clause wins. "
                    + "Off bypasses drops/equipment/preserve; invalid or unmatched values fail open."
            );
            BattleSessionAutoSLNetherMiniBossStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherMiniBossStrategy",
                NetherStrategyDefaults.MiniBoss,
                "Same floor-aware grammar as NetherBattleStrategy. The current ConfigEntry.Value is read for every response, so cfg reload applies next response. "
                    + "EquipmentOnly and Preserve AND/OR are global filters used only for non-Off targets."
            );
            BattleSessionAutoSLNetherBossStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherBossStrategy",
                NetherStrategyDefaults.Boss,
                "Floor-aware strategy grammar: selector=target; selector supports N, N-M, N-*, *, and comma lists. "
                    + "Targets are Off, NoEffect, Silver, Purple, Gold, Red, UniqueWeapon. Ranges are inclusive; the last matching clause wins. "
                    + "Off bypasses drop, equipment, and preserve evaluation. Invalid or unmatched strategies fail open; e.g. *=Gold;100,110=Red."
            );
            BattleSessionAutoSLNether2BattleStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "Nether2BattleStrategy",
                Nether2StrategyDefaults.Battle,
                "Nether2 (BattleQuestType=111) Battle/Event/Roulette/GreedAltar floor strategy. Same grammar as NetherBattleStrategy."
            );
            BattleSessionAutoSLNether2MiniBossStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "Nether2MiniBossStrategy",
                Nether2StrategyDefaults.MiniBoss,
                "Nether2 (BattleQuestType=111) MiniBoss floor strategy. Same grammar as NetherBattleStrategy."
            );
            BattleSessionAutoSLNether2BossStrategy = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "Nether2BossStrategy",
                Nether2StrategyDefaults.Boss,
                "Nether2 (BattleQuestType=111) Boss floor strategy. Same grammar as NetherBattleStrategy."
            );
            BattleSessionAutoSLNetherMinimumEquipmentRank = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherMinimumEquipmentRank",
                0,
                "Nether1 装备袋最低 Rank 过滤（0 表示停用，有效范围 0..7）；非 0 时要求 NetherEquipmentOnly=true。"
            );
            BattleSessionAutoSLNether2MinimumEquipmentRank = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "Nether2MinimumEquipmentRank",
                0,
                "Nether2 装备袋最低 Rank 过滤（0 表示停用，有效范围 0..7）；非 0 时要求 NetherEquipmentOnly=true。"
                    + "2104xx 动态袋在 Nether2 中于 <=6 时匹配，在 >=7 或 Nether1 中 fail-closed。"
            );
            BattleSessionAutoSLNetherEquipmentOnly = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherEquipmentOnly",
                true,
                "Nether 主数据交叉验证：\n"
                    + "- true（默认）：只接受 MItems.type=91 的 NetherEquipment 装备袋与武器 BOX（如 190049），"
                    + "Gold/Red 候选还要求 MItems.rarity == 掉落 rarity_level。\n"
                    + "- false：跳过装备袋分类，任意敌人掉落均可按所选策略目标命中。\n"
                    + "普通袋实测可能是掉落 rarity_level=0、MItems.rarity=1/2，"
                    + "所以未命中所选策略目标前不会因二者不同而报错。\n"
                    + "NetherPreserveItemIds 是独立的 type=90/91 白名单分支，"
                    + "由 NetherPreserveMode 决定如何与装备目标组合。"
            );
            BattleSessionAutoSLNetherWeaponTypes = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherWeaponTypes",
                NetherWeaponTypeFilter.Any,
                "Nether 装备袋类型多选过滤器：\n"
                    + "- Any（默认）：不筛选武器/防具/饰品类型，保持旧版行为。\n"
                    + "- 可用英文逗号组合：OneHandSword, GreatSword, Fists, Bow, Gun, Staff, Grimoire, Pickel, Mail, Cloak, WorkWear, Accessory。\n"
                    + "只作用于已验证 MItems.type=91 的装备袋；非装备袋 BOX（如 190049）在非 Any 时跳过且不报错。"
                    + "启用非 Any 时必须保持 NetherEquipmentOnly=true。\n"
                    + "无法解析袋子类型或配置非法时会 accept-error 并放行当前响应，避免无限重投。"
            );
            BattleSessionAutoSLNetherPreserveMode = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherPreserveMode",
                NetherPreserveMode.AND,
                "NetherPreserveItemIds 与装备匹配分支的组合方式：\n"
                    + "- AND（默认）：同一次开战响应必须同时包含装备目标和至少一个白名单物品。\n"
                    + "- OR：出现装备目标或至少一个白名单物品，任一成立即停止重投。\n"
                    + "当 NetherPreserveItemIds 留空时，保留分支禁用，本项不生效，"
                    + "仍只按装备匹配分支判断。"
            );
            BattleSessionAutoSLNetherPreserveItemIds = configFile.Bind(
                "BattleSessionAutoSL.Targets",
                "NetherPreserveItemIds",
                string.Empty,
                "Nether MItems.type=90 或 91 物品保留白名单；填写十进制 item ID，"
                    + "多个 ID 用逗号、分号或空白分隔。默认留空表示禁用。\n"
                    + "只检查 enemies[*].drops；与装备匹配分支的 AND/OR 组合"
                    + "由 NetherPreserveMode 控制。\n"
                    + "白名单分支识别 content_type=30/31 且 MItems.type=90/91；"
                    + "type=91 命中后仍参与装备分支评估，可在 PreserveMode=AND 下同时满足两侧。\n"
                    + "当前可配置示例 ID：\n"
                    + "- 200001 = Lost Signal「深渊」：战败时也可带回已获得物品\n"
                    + "- 200002 = Gate Key「深渊」：深渊入场道具\n"
                    + "- 200003 = 被侵蚀的齿轮：深部调查素材\n"
                    + "- 200004 = 侵蚀方块：深部调查素材\n"
                    + "- 200005 = 被侵蚀的宝石：深部调查素材\n"
                    + "- 200006 = 被侵蚀的结晶：深部调查素材\n"
                    + "- 190049 = rank6武器BOX（type=91, content_type=30）\n"
                    + "示例（保留全部深部调查素材）：200003,200004,200005,200006\n"
                    + "无效 ID、非 type=90/91 ID 或主数据缺失会 accept-error 并放行，避免卡死。"
            );
            TavernAutoSLFirstCardTarget = configFile.Bind(
                "TavernAutoSL",
                "FirstCardTarget",
                "cook",
                "F11 酒馆/娼馆首轮卡组自动 SL 目标。只接受 5% All 卡；"
                    + "可选 off、cook、waitress、drink。默认 cook。"
            );
            #endregion

            #region Translation
            Translation = configFile.Bind(
                "Translation",
                "Enabled",
                true,
                "是否开启游戏内剧情翻译"
            );
            DictionaryCDN = configFile.Bind(
                "Translation",
                "DictionaryCDN",
                TranslationPaths.DefaultDictionaryCdn,
                "上游静态翻译字典 CDN 根地址（修改后重启生效）"
            );
            ManifestRootURL = configFile.Bind(
                "Translation",
                "ManifestRootURL",
                TranslationPaths.DefaultManifestRootUrl,
                "上游 Yaku 扁平 MD5 清单 API 根地址（修改后重启生效）"
            );
            TranslationLanguage = configFile.Bind(
                "Translation",
                "Language",
                TranslationPaths.DefaultLanguage,
                "翻译语言代码（URL 与静态缓存目录自动规范化为 BCP-47，如 zh-Hans）"
            );
            TranslationCryptoTag = configFile.Bind(
                "Translation.Crypto",
                "Tag",
                "ENC:",
                "翻译文本加密标签（可选）"
            );
            TranslationCryptoKey = configFile.Bind(
                "Translation.Crypto",
                "Key",
                "woshitonghuadawang",
                "翻译文本解密密钥（可选）"
            );
            #endregion

            #region Font
            FontBundlePath = configFile.Bind(
                "Translation.Font",
                "AssetBundlePath",
                $"{MyPluginInfo.PLUGIN_GUID}/fonts/ttcuyuanj",
                "TMP字体AssetBundle的路径，默认相对于插件目录，也可使用绝对路径"
            );
            #endregion

            #region Collector
            MTApiKey = configFile.Bind(
                "MachineTranslation",
                "ApiKey",
                "",
                "API 密钥（Engine=claude 时填入 Anthropic API Key；Engine=openai 且使用云端 OpenAI 时填入 OpenAI API Key）。Ollama 等本地服务留空即可"
            );
            CollectText = configFile.Bind(
                "Collector",
                "CollectText",
                true,
                "是否收集游戏内出现的原文（道具说明等）到 dump 目录，用于建立翻译数据。默认开启，写盘开销极小，可持续为社区贡献覆盖"
            );
            ClassifyText = configFile.Bind(
                "Collector",
                "ClassifyText",
                true,
                "是否启用启发式文本分类器，将通用 UI 文本自动归入 equipment_effect/facility/bar/mission/materials/abyss_code/dialogue/system/ui_misc 子类别，便于分类校对。关闭时全部归入 ui_misc"
            );
            #endregion

            #region MachineTranslation
            MTEnabled = configFile.Bind(
                "MachineTranslation",
                "Enabled",
                false,
                "是否启用机翻预处理：平时收集字典未命中的日文，启动时后台批量调用本地翻译引擎翻译并缓存（非实时，需自行运行翻译服务，如 ollama）"
            );
            MTNovelMode = configFile.Bind(
                "MachineTranslation",
                "NovelMode",
                NovelMachineTranslationMode.Script,
                "剧情机翻模式：Script 在取得完整剧本时整幕翻译并严格校验结构，失败自动回退 Sentence；Sentence 始终逐句翻译"
            );
            MTEngine = configFile.Bind(
                "MachineTranslation",
                "Engine",
                "openai",
                "翻译引擎类型，可选：openai（OpenAI兼容，如 LM Studio）、ollama、sugoi、libre"
            );
            MTEndpoint = configFile.Bind(
                "MachineTranslation",
                "Endpoint",
                "http://127.0.0.1:11434/v1/chat/completions",
                "本地翻译服务的完整 API 地址。ollama(OpenAI兼容)默认 http://127.0.0.1:11434/v1/chat/completions；sugoi 通常 http://127.0.0.1:14366/；libre 通常 http://127.0.0.1:5000/translate"
            );
            MTModel = configFile.Bind(
                "MachineTranslation",
                "Model",
                "qwen2.5:3b",
                "模型名称（openai/ollama 引擎使用），如 qwen2.5:3b（质量更好可换 qwen2.5:7b）。sugoi/libre 可留空"
            );
            MTTimeout = configFile.Bind(
                "MachineTranslation",
                "TimeoutSeconds",
                90,
                "单次翻译请求超时秒数"
            );
            MTRequestPerSecond = configFile.Bind(
                "MachineTranslation",
                "llmRequestPerSecond",
                2,
                "每秒最多向 LLM Endpoint 发起的请求数"
            );
            MTRequestMaxInFlight = configFile.Bind(
                "MachineTranslation",
                "llmRequestMaxInFlight",
                10,
                "同时等待 LLM 响应的请求上限"
            );
            MTTranslatePeriod = configFile.Bind(
                "MachineTranslation",
                "llmTranslatePeriod",
                30,
                "待翻译队列的周期清理和重试间隔（秒）"
            );
            MTRetryCount = configFile.Bind(
                "MachineTranslation",
                "llmRetryCount",
                3,
                "请求失败后的快速低优先级重试次数；超过后只在周期清理时重试"
            );
            #endregion
        }

        /// <summary>
        /// 绑定配置变更日志输出。
        /// </summary>
        private static void BindSettingChangedLog(ConfigFile configFile)
        {
            configFile.SettingChanged += (_, e) =>
            {
                var c = e.ChangedSetting;
                Logger.Info(
                    $"[{c.Definition.Section}] {c.Definition.Key} => {c.BoxedValue}"
                );
                Toast.Info($"[{c.Definition.Section}]", $"{c.Definition.Key} => {c.BoxedValue}");

                if (c == DictionaryCDN || c == ManifestRootURL)
                    ValidateTranslationUrls();
                if (c == MTEnabled && MTEnabled.Value)
                    Services.MachineTranslator.WakeQueue();
            };
        }
    }
}
