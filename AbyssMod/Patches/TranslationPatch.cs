using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Absf;
using Absf.Novel;
using Il2CppSystem;
using Il2CppSystem.Collections.Generic;
using Il2CppSystem.Threading;
using AbyssMod.Services;
using Project;
using Project.Interaction;
using Project.Library;
using Project.MainStory;
using Project.Novel;
using Project.Outgame;
using Project.User;

namespace AbyssMod.Patches;

/// <summary>
/// 剧情翻译补丁：标题、人名、对话文本的翻译注入。
/// </summary>
[HarmonyPatch]
public static class TranslationPatch
{
    private const string UserPlaceholder = "<user>";
    private const string HiddenUserPlaceholder = "%user%";
    private static NovelController _novelController;
    private static NovelViewMessageWindow _messageWindow;
    private static NovelText _messageText;
    private static NovelViewMessageWindow _staticMessageWindow;
    private static NovelText _staticMessageText;
    private static StaticNovelMessageState _staticMessageState;
    private static string _machineTranslationSource;
    private static string _displayedMachineTranslation;
    private static bool _refreshingMessage;
    private static bool _refreshingOverlay;
    private static NovelModelSelect _selectModel;
    private static int _nextChoiceSlot;
    private static readonly NovelOverlayTracker<int> _choiceTracker = new();
    private static readonly System.Collections.Generic.List<(NovelModelDotBalloon Model, CommandDotMessageData Data)> _activeBalloons = new();
    private static readonly NovelOverlayTracker<NovelModelDotBalloon> _balloonTracker =
        new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private static NovelModelMessageText _centerMessageModel;
    private static CommandMessageTextData _centerMessageData;
    private static readonly NovelOverlayTracker<int> _centerTracker = new();
    private static string NovelId
    {
        get => _novelController?._common?.ScriptId ?? string.Empty;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelController), nameof(NovelController.InitNovel))]
    public static void InitNovelController(NovelController __instance)
    {
        _novelController = __instance;
        ClearStaticMessage();
        ClearMachineTranslationMessage();
        ClearNovelOverlays();
    }

    public static bool TryGetCurrentNovel(
        out System.Collections.Generic.Dictionary<string, string> translation
    )
    {
        return TryGetNovel(NovelId, out translation);
    }

    private static bool TryGetNovel(
        string novelId,
        out System.Collections.Generic.Dictionary<string, string> translation
    )
    {
        translation = null;
        var trans = TranslationManager.Current;
        return Config.Translation.Value
            && trans != null
            && !string.IsNullOrEmpty(novelId)
            && trans.Novels.TryGetValue(novelId, out translation);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NovelPathUtility), nameof(NovelPathUtility.GetNovelScenarioDirectory))]
    public static void SetupTranslation(string novelId)
    {
        var trans = TranslationManager.Current;
        if (!Config.Translation.Value || trans == null || string.IsNullOrEmpty(novelId))
            return;

        Logger.Info($"NovelId: {novelId}");
        trans.EnsureNovelTranslationLoaded(novelId);
    }

    [HarmonyPostfix]
    [HarmonyPatch(
        typeof(NovelPathUtility),
        nameof(NovelPathUtility.GetNovelScriptFileAssetDirectory)
    )]
    public static void SetupScriptFileAssetTranslation(string novelId)
    {
        SetupTranslation(novelId);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(ScenarioData), "Project_Novel_IScenarioData_GetScript")]
    public static void PreloadScenarioMachineTranslations(
        ScenarioData __instance,
        NovelScriptCommands __result
    )
    {
        if (!Config.Translation.Value
            || __instance == null
            || __result == null)
            return;

        try
        {
            string sceneId = __instance._scriptId;
            if (string.IsNullOrEmpty(sceneId))
                return;

            var rows = new System.Collections.Generic.List<
                System.Collections.Generic.IReadOnlyList<string>
            >(__result.Count);
            for (int i = 0; i < __result.Count; i++)
            {
                NovelArguments args = __result[i];
                if (args?._list == null)
                    continue;

                try
                {
                    var row = new string[args._list.Count];
                    for (int j = 0; j < row.Length; j++)
                        row[j] = args.GetString(j);
                    rows.Add(row);
                }
                catch { }
            }

            var scene = NovelScenarioCandidateCollector.Capture(
                rows,
                rows.Count == __result.Count
            );
            var trans = TranslationManager.Current;
            if (trans != null)
            {
                foreach (
                    string segmentId in NovelScenarioCandidateCollector.CollectSceneIds(
                        sceneId,
                        scene
                    )
                )
                    trans.EnsureNovelTranslationLoaded(segmentId);
            }
            if (!Config.MTEnabled.Value)
                return;
            var candidates = scene.Candidates;
            var (pending, staticHits, knownHits) = NovelScenarioCandidateCollector.FilterCandidates(
                sceneId,
                scene,
                static (activeId, text) =>
                    TryGetNovel(activeId, out var staticTranslations)
                    && staticTranslations != null
                    && staticTranslations.TryGetValue(text, out string translated)
                    && !string.IsNullOrEmpty(translated),
                static text =>
                {
                    string known = TextTranslator.TranslateKnown(TextClassifier.Dialogue, text);
                    return !string.Equals(text, known, System.StringComparison.Ordinal);
                }
            );

            Logger.Info(
                $"[NovelScriptMT] capture scene={sceneId} rows={rows.Count}/{__result.Count} "
                    + $"complete={scene.IsComplete} kanaCandidates={candidates.Count} "
                    + $"staticHits={staticHits} knownHits={knownHits} unresolved={pending.Count}"
            );
            MachineTranslator.PreloadNovelScene(
                sceneId,
                scene,
                pending
            );
        }
        catch (System.Exception e)
        {
            Logger.Warn($"[NovelScriptMT] capture-failed error={e.Message}");
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(NovelScriptInfoUtility), nameof(NovelScriptInfoUtility.GetScriptInfo))]
    public static void SetTitleAndDescription(ValueTuple<string, string> __result)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || __result == null)
            return;

        if (!string.IsNullOrEmpty(__result.Item1))
            __result.Item1 = ResolveMetadataText(
                TranslationManager.Current.Titles,
                "titles",
                __result.Item1
            );

        if (!string.IsNullOrEmpty(__result.Item2))
            __result.Item2 = ResolveMetadataText(
                TranslationManager.Current.Descriptions,
                TextClassifier.Dialogue,
                __result.Item2
            );
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelTitle), nameof(NovelTitle.SetTitle))]
    public static void SetTitle(ref string title)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || string.IsNullOrEmpty(title))
            return;

        title = ResolveMetadataText(TranslationManager.Current.Titles, "titles", title);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelViewMessageWindow), nameof(NovelViewMessageWindow.SetName))]
    public static void SetName(ref string name)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || string.IsNullOrEmpty(name))
            return;

        if (TranslationManager.Current.Names.TryGetValue(name, out string tName) && !string.IsNullOrEmpty(tName))
        {
            name = tName;
            return;
        }

        name = TextTranslator.Process(TextClassifier.Name, name);
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelText), nameof(NovelText.Parse))]
    public static void SetText(NovelText __instance, List<Letter> letters, ref string message)
    {
        var parentWindow = __instance.GetComponentInParent<NovelViewMessageWindow>();
        if (NovelMessageRefreshPolicy.ShouldResetCurrentMessage(
                belongsToCurrentMessage: parentWindow != null,
                isRefreshReplay: _refreshingMessage))
        {
            ClearStaticMessage();
            ClearMachineTranslationMessage();
            if (!string.IsNullOrEmpty(message))
                CaptureStaticMessage(
                    parentWindow,
                    __instance,
                    message,
                    translated: null,
                    displayedTranslated: false
                );
        }

        if (!NovelMessageRefreshPolicy.ShouldProcessNovelText(
                translationEnabled: Config.Translation.Value,
                isRefreshReplay: _refreshingMessage,
                message: message))
            return;

        if (!Config.Translation.Value)
            return;

        if (TryGetCurrentNovel(out var translation)
            && translation.TryGetValue(message, out string staticTranslation)
            && !string.IsNullOrEmpty(staticTranslation))
        {
            CaptureStaticMessage(
                parentWindow,
                __instance,
                message,
                staticTranslation,
                displayedTranslated: true
            );
            NovelTextTranslation.TryTranslate(
                translation,
                message,
                GetDisplayUserName(),
                out message
            );
            return;
        }

        // Parse is the verified full-sentence boundary used by the live story view. It must
        // resolve the MT cache before the game creates the individual letter TMP objects.
        string original = message;
        string source = TextTranslator.Process(TextClassifier.Dialogue, original);
        bool usedMachineTranslationPath = string.Equals(
            original,
            source,
            System.StringComparison.Ordinal
        );
        string resolved = usedMachineTranslationPath
            ? ResolveMachineTranslation(source)
            : source;
        if (parentWindow != null
            && !string.Equals(original, resolved, System.StringComparison.Ordinal))
        {
            CaptureStaticMessage(
                parentWindow,
                __instance,
                original,
                resolved,
                displayedTranslated: true
            );
        }

        if (usedMachineTranslationPath
            && NovelMessageRefreshPolicy.ShouldTrackRefreshCandidate(
                translationEnabled: Config.Translation.Value,
                belongsToCurrentMessage: parentWindow != null,
                source: source,
                displayed: resolved)
            && TextTranslator.HasKana(source))
            TrackMachineTranslationMessage(parentWindow, __instance, source, displayed: resolved);
        message = NovelTextTranslation.ExpandUserPlaceholder(resolved, GetDisplayUserName());
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelText), nameof(NovelText.Show))]
    public static void ShowMachineTranslationImmediately(ref bool isImmediately)
    {
        if (_refreshingMessage)
            isImmediately = true;
    }

    /// <summary>
    /// Invoked on the Unity main thread. It replaces only the still-current, fully displayed
    /// message after its complete-source LLM result enters the cache.
    /// </summary>
    public static void RefreshCurrentMessage()
    {
        RefreshStaticMessage();
        RefreshMachineTranslationMessage();
        RefreshNovelOverlays();
    }

    private static void RefreshStaticMessage()
    {
        if (_staticMessageWindow == null || _staticMessageText == null || _staticMessageState == null)
            return;

        try
        {
            if (Config.Translation.Value)
            {
                RequestCurrentNovelTranslation();
                if (TryGetCurrentNovel(out var translation)
                    && !string.IsNullOrEmpty(_staticMessageState.Source)
                    && translation.TryGetValue(_staticMessageState.Source, out string translated)
                    && NovelMessageRefreshPolicy.HasAuthoritativeTranslation(translated))
                {
                    _staticMessageState.SetTranslation(translated);
                    ClearMachineTranslationMessage();
                }
                else
                    ResolveCurrentMessageFallback();
            }

            if (!_staticMessageState.TrySelect(Config.Translation.Value, out string message))
                return;

            if (string.Equals(
                    _machineTranslationSource,
                    _staticMessageState.Source,
                    System.StringComparison.Ordinal
                ))
                _displayedMachineTranslation = message;
            if (Config.Translation.Value)
                message = NovelTextTranslation.ExpandUserPlaceholder(message, GetDisplayUserName());

            ReplayMessage(_staticMessageWindow, _staticMessageText, message);
            Logger.Info("Current static novel message refreshed");
        }
        catch (System.Exception e)
        {
            Logger.Warn($"Current static novel message refresh failed: {e.Message}");
        }
    }

    private static void RefreshMachineTranslationMessage()
    {
        if (!Config.Translation.Value
            || _messageWindow == null
            || string.IsNullOrEmpty(_machineTranslationSource))
            return;

        try
        {
            if (!MachineTranslator.TryGetCachedTranslation(_machineTranslationSource, out var translated))
            {
                ResolveMachineTranslation(_machineTranslationSource);
                return;
            }

            bool shouldRefresh = NovelMessageRefreshPolicy.ShouldRefresh(
                translationEnabled: Config.Translation.Value,
                typewriterFinished: !_messageWindow._isPlay,
                source: _machineTranslationSource,
                displayed: _displayedMachineTranslation,
                translated: translated
            );
            if (!shouldRefresh)
                return;

            _displayedMachineTranslation = translated;
            _staticMessageState?.SetDisplayedTranslation(translated);
            translated = NovelTextTranslation.ExpandUserPlaceholder(translated, GetDisplayUserName());
            ReplayMessage(_messageWindow, _messageText, translated);
        }
        catch (System.Exception e)
        {
            Logger.Warn($"RefreshCurrentMessage failed: {e.Message}");
        }
    }

    private static void CaptureStaticMessage(
        NovelViewMessageWindow messageWindow,
        NovelText messageText,
        string source,
        string translated,
        bool displayedTranslated
    )
    {
        if (messageWindow == null || messageText == null)
            return;

        _staticMessageWindow = messageWindow;
        _staticMessageText = messageText;
        _staticMessageState = new StaticNovelMessageState(source, translated, displayedTranslated);
    }

    private static void RequestCurrentNovelTranslation()
    {
        var trans = TranslationManager.Current;
        if (!Config.Translation.Value
            || trans == null
            || string.IsNullOrEmpty(NovelId)
            || trans.Novels.ContainsKey(NovelId))
            return;

        trans.RequestNovelTranslation(NovelId);
    }

    private static void ResolveCurrentMessageFallback()
    {
        string original = _staticMessageState?.Source;
        if (string.IsNullOrEmpty(original))
            return;

        string source = TextTranslator.Process(TextClassifier.Dialogue, original);
        if (!string.Equals(original, source, System.StringComparison.Ordinal))
        {
            _staticMessageState.SetTranslation(source);
            ClearMachineTranslationMessage();
            return;
        }

        if (MachineTranslator.TryGetCachedTranslation(source, out _))
        {
            TrackMachineTranslationMessage(
                _staticMessageWindow,
                _staticMessageText,
                source,
                displayed: _displayedMachineTranslation ?? source
            );
            if (_staticMessageWindow._isPlay)
                return;
        }
        else if (TextTranslator.HasKana(source))
        {
            TrackMachineTranslationMessage(
                _staticMessageWindow,
                _staticMessageText,
                source,
                displayed: _displayedMachineTranslation ?? source
            );
        }
    }

    private static void TrackMachineTranslationMessage(
        NovelViewMessageWindow messageWindow,
        NovelText messageText,
        string source,
        string displayed
    )
    {
        if (ReferenceEquals(_messageWindow, messageWindow)
            && ReferenceEquals(_messageText, messageText)
            && string.Equals(_machineTranslationSource, source, System.StringComparison.Ordinal))
            return;

        _messageWindow = messageWindow;
        _messageText = messageText;
        _machineTranslationSource = source;
        _displayedMachineTranslation = displayed;
    }

    private static void ClearStaticMessage()
    {
        _staticMessageWindow = null;
        _staticMessageText = null;
        _staticMessageState?.Clear();
        _staticMessageState = null;
    }

    private static void ClearMachineTranslationMessage()
    {
        _messageWindow = null;
        _messageText = null;
        _machineTranslationSource = null;
        _displayedMachineTranslation = null;
    }

    private static void ReplayMessage(
        NovelViewMessageWindow messageWindow,
        NovelText messageText,
        string message
    )
    {
        _refreshingMessage = true;
        try
        {
            var letters = messageWindow._letters;
            messageText.ReturnLetterObj(letters);
            letters.Clear();
            messageText.Parse(letters, message);
            messageText.Show(letters, messageWindow._LineYPosPairs, messageText._isAdult, isImmediately: true);
        }
        finally
        {
            _refreshingMessage = false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NovelLogAddDelegate(
        System.IntPtr instancePtr,
        System.IntPtr scriptIdPtr,
        System.IntPtr assetIdPtr,
        System.IntPtr charaNamePtr,
        System.IntPtr messagePtr,
        System.IntPtr logIdPtr,
        System.IntPtr voicePtr,
        System.IntPtr cancellationTokenSourcePtr,
        System.IntPtr methodInfo
    );

    private static INativeDetour _novelLogAddDetour;
    private static NovelLogAddDelegate _novelLogAddCallback;
    private static NovelLogAddDelegate _novelLogAddTrampoline;

    internal static PatchPreflightPolicy.PatchTargetSpec NovelLogAddTargetSpec { get; } =
        new(
            nameof(TranslationPatch),
            "SetLogAdd#1",
            typeof(NovelModelMessageLog).FullName,
            nameof(NovelModelMessageLog.Add),
            new[]
            {
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(NovelSound),
                typeof(CancellationToken),
            }
        );

    internal static System.IntPtr PrepareNovelLogAddDetour()
    {
        NativeDetourHelper.RequireWindowsX64CancellationTokenClass("NovelModelMessageLog.Add");
        return NativeDetourHelper.ResolveMethodPointer(
            typeof(NovelModelMessageLog),
            nameof(NovelModelMessageLog.Add),
            new[]
            {
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(NovelSound),
                typeof(CancellationToken),
            },
            typeof(void)
        );
    }

    internal static void InstallNovelLogAddDetour(System.IntPtr methodPointer)
    {
        if (_novelLogAddDetour != null)
            return;

        _novelLogAddCallback = DetourNovelLogAdd;
        _novelLogAddDetour = INativeDetour.CreateAndApply(
            methodPointer,
            _novelLogAddCallback,
            out _novelLogAddTrampoline
        );
    }

    private static void DetourNovelLogAdd(
        System.IntPtr instancePtr,
        System.IntPtr scriptIdPtr,
        System.IntPtr assetIdPtr,
        System.IntPtr charaNamePtr,
        System.IntPtr messagePtr,
        System.IntPtr logIdPtr,
        System.IntPtr voicePtr,
        System.IntPtr cancellationTokenSourcePtr,
        System.IntPtr methodInfo
    )
    {
        NovelLogAddDelegate trampoline = _novelLogAddTrampoline;
        if (trampoline == null)
            return;

        try
        {
            if (_refreshingMessage)
                return;

            string charaName = IL2CPP.Il2CppStringToManaged(charaNamePtr);
            string hiddenCharaName = HideUserPlaceholder(charaName);
            if (!ReferenceEquals(hiddenCharaName, charaName))
                charaNamePtr = IL2CPP.ManagedStringToIl2Cpp(hiddenCharaName);

            string message = IL2CPP.Il2CppStringToManaged(messagePtr);
            string hiddenMessage = HideUserPlaceholder(message);
            if (!ReferenceEquals(hiddenMessage, message))
                messagePtr = IL2CPP.ManagedStringToIl2Cpp(hiddenMessage);
        }
        catch (System.Exception ex)
        {
            Logger.Error($"[TranslationPatch] SetLogAdd native detour failed: {ex}");
        }

        trampoline(
            instancePtr,
            scriptIdPtr,
            assetIdPtr,
            charaNamePtr,
            messagePtr,
            logIdPtr,
            voicePtr,
            cancellationTokenSourcePtr,
            methodInfo
        );
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelLogPopup), nameof(NovelLogPopup.SetData))]
    public static void SetLog(ref List<NovelLogData> dataList)
    {
        List<NovelLogData> list = new();
        string displayName = GetDisplayUserName();
        foreach (var data in dataList)
        {
            string name = RestoreUserPlaceholder(data.Name);
            string message = RestoreUserPlaceholder(data.Message);

            if (Config.Translation.Value)
            {
                var trans = TranslationManager.Current;
                if (
                    !string.IsNullOrEmpty(name)
                    && trans != null
                    && trans.Names.TryGetValue(name, out string tName)
                )
                    name = tName;

                TryGetNovel(data.ScriptId, out var translation);
                MachineTranslator.TryGetCachedTranslation(message, out string cachedTranslation);
                message = NovelTextTranslation.Resolve(
                    translation,
                    message,
                    cachedTranslation,
                    displayName
                );
            }

            list.Add(
                new NovelLogData(
                    data.ScriptId,
                    data.AssetId,
                    name,
                    message,
                    data.LogId,
                    data.Voice,
                    data.Ct
                )
            );
        }
        dataList = list;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelModelDotBalloon), nameof(NovelModelDotBalloon.StartBalloonMessage))]
    public static void SetBalloon(
        NovelModelDotBalloon __instance,
        CommandDotMessageData messageData
    )
    {
        if (__instance != null)
        {
            _balloonTracker.Remove(__instance);
            _activeBalloons.RemoveAll(item => item.Model == null || ReferenceEquals(item.Model, __instance));
        }

        if (messageData == null || string.IsNullOrEmpty(messageData.Message))
            return;

        string source = messageData.Message;
        string unexpanded = ResolveUnexpandedNovelText(source);
        messageData.Message = ExpandUserPlaceholder(unexpanded, GetDisplayUserName());
        if (__instance != null)
        {
            bool track = TextTranslator.HasKana(source);
            _balloonTracker.Record(__instance, source, unexpanded, track);
            if (track)
                _activeBalloons.Add((__instance, messageData));
        }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelModelSelect), nameof(NovelModelSelect.SetSelect))]
    public static void TranslateSelections(NovelModelSelect __instance, ref string __1)
    {
        if (__instance != null
            && (!ReferenceEquals(_selectModel, __instance)
                || __instance._distSelect == null
                || __instance._distSelect.Count == 0))
        {
            _selectModel = __instance;
            _nextChoiceSlot = 0;
            _choiceTracker.Clear();
        }

        int slot = __instance?._distSelect != null
            ? __instance._distSelect.Count
            : _nextChoiceSlot;
        _nextChoiceSlot = slot + 1;

        if (string.IsNullOrEmpty(__1))
        {
            _choiceTracker.Record(slot, __1, __1, trackForRefresh: false);
            return;
        }

        string source = __1;
        string unexpanded = ResolveUnexpandedNovelText(source);
        __1 = ExpandUserPlaceholder(unexpanded, GetDisplayUserName());
        _choiceTracker.Record(slot, source, unexpanded, TextTranslator.HasKana(source));
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(NovelCmdMessageTextCenter),
        nameof(NovelCmdMessageTextCenter.OnCommandStartASync)
    )]
    public static void HideCenterTextUserPlaceholder(NovelArguments args)
    {
        string message = args.GetString(2);
        if (ContainsUserPlaceholder(message))
            args._list[2] = NovelArgument.SetString(HideUserPlaceholder(message));
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(NovelModelMessageText), nameof(NovelModelMessageText.SetMessage))]
    public static void TranslateCenterText(
        NovelModelMessageText __instance,
        CommandMessageTextData data
    )
    {
        if (_refreshingOverlay)
            return;

        _centerMessageModel = __instance;
        _centerMessageData = data;
        _centerTracker.Clear();
        if (data == null)
            return;

        string source = RestoreUserPlaceholder(data.Message);
        if (string.IsNullOrEmpty(source))
        {
            data.Message = source;
            return;
        }

        string unexpanded = ResolveUnexpandedNovelText(source);
        data.Message = ExpandUserPlaceholder(unexpanded, GetDisplayUserName());
        if (__instance != null)
            _centerTracker.Record(0, source, unexpanded, TextTranslator.HasKana(source));
    }

    [HarmonyPostfix]
    [HarmonyPatch(
        typeof(LibraryNovelPlayPopupController),
        nameof(LibraryNovelPlayPopupController.InitializePopup)
    )]
    public static void SetLibraryPopup(LibraryNovelPlayPopupController __instance, TextPopup popup)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || __instance?._model == null || popup == null)
            return;

        string title = __instance._model.Title;
        if (!string.IsNullOrEmpty(title) && popup._titleText != null)
        {
            string translatedTitle = ResolveMetadataText(
                TranslationManager.Current.Titles,
                "titles",
                title
            );
            if (!string.Equals(title, translatedTitle, System.StringComparison.Ordinal))
                popup._titleText.text = translatedTitle;
        }

        string description = __instance._model.Description;
        if (!string.IsNullOrEmpty(description) && popup._contentText != null)
        {
            string translatedDescription = ResolveMetadataText(
                TranslationManager.Current.Descriptions,
                TextClassifier.Dialogue,
                description
            );
            if (!string.Equals(description, translatedDescription, System.StringComparison.Ordinal))
                popup._contentText.text = translatedDescription;
        }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(StoryQuestDetailPopup), nameof(StoryQuestDetailPopup.Setup))]
    public static void SetStoryQuestDetail(StoryQuestDetailPopup __instance)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || __instance?._storyDescription == null)
            return;

        string description = __instance._storyDescription.text;
        if (string.IsNullOrEmpty(description))
            return;

        string translated = ResolveMetadataText(
            TranslationManager.Current.Descriptions,
            TextClassifier.Dialogue,
            description
        );
        if (!string.Equals(description, translated, System.StringComparison.Ordinal))
            __instance._storyDescription.text = translated;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(ConfirmEventStoryPopup),
        nameof(ConfirmEventStoryPopup.InitializeView)
    )]
    public static void SetConfirmEventStoryPopup(ref string novelName)
    {
        if (!Config.Translation.Value || TranslationManager.Current == null || string.IsNullOrEmpty(novelName))
            return;

        novelName = ResolveMetadataText(
            TranslationManager.Current.Titles,
            "titles",
            novelName
        );
    }

    private static bool ContainsUserPlaceholder(string value) =>
        !string.IsNullOrEmpty(value) && value.Contains(UserPlaceholder, System.StringComparison.Ordinal);

    private static string HideUserPlaceholder(string value) =>
        value?.Replace(UserPlaceholder, HiddenUserPlaceholder, System.StringComparison.Ordinal);

    private static string RestoreUserPlaceholder(string value) =>
        value?.Replace(HiddenUserPlaceholder, UserPlaceholder, System.StringComparison.Ordinal);

    private static string GetDisplayUserName()
    {
        try
        {
            string userName = Engine.Get<UserData>().UserStatus.Name.Value;
            return StringUtility.ToDisplayUserName(userName);
        }
        catch
        {
            return null;
        }
    }

    private static string ExpandUserPlaceholder(string value, string displayName)
    {
        return NovelTextTranslation.ExpandUserPlaceholder(value, displayName);
    }

    private static string ResolveImmediateNovelText(string message) =>
        ExpandUserPlaceholder(ResolveUnexpandedNovelText(message), GetDisplayUserName());

    private static string ResolveUnexpandedNovelText(string message)
    {
        if (string.IsNullOrEmpty(message))
            return message;

        if (TryGetCurrentNovel(out var translation)
            && translation != null
            && translation.TryGetValue(message, out string staticTranslated)
            && !string.IsNullOrEmpty(staticTranslated))
            return staticTranslated;

        string source = TextTranslator.Process(TextClassifier.Dialogue, message);
        return !string.Equals(message, source, System.StringComparison.Ordinal)
            ? source
            : ResolveMachineTranslation(source);
    }

    private static bool TryGetCachedNovelOverlayTranslation(string source, out string translated)
    {
        translated = null;
        if (string.IsNullOrEmpty(source))
            return false;

        if (TryGetCurrentNovel(out var staticTable)
            && staticTable != null
            && staticTable.TryGetValue(source, out string staticValue)
            && !string.IsNullOrEmpty(staticValue))
        {
            translated = staticValue;
            return true;
        }

        string known = TextTranslator.TranslateKnown(TextClassifier.Dialogue, source);
        if (!string.Equals(source, known, System.StringComparison.Ordinal))
        {
            translated = known;
            return true;
        }

        return MachineTranslator.TryGetCachedTranslation(source, out translated);
    }

    private static void RefreshNovelOverlays()
    {
        if (!Config.Translation.Value)
            return;

        RefreshNovelChoices();

        for (int i = _activeBalloons.Count - 1; i >= 0; i--)
        {
            var (model, data) = _activeBalloons[i];
            try
            {
                var wrapper = model?.DotNovelBalloon;
                if (model == null
                    || !model.IsUse
                    || wrapper == null
                    || !wrapper.IsUse
                    || !_balloonTracker.TryGetSource(model, out string source))
                {
                    if (model != null)
                        _balloonTracker.Remove(model);
                    _activeBalloons.RemoveAt(i);
                    continue;
                }

                if (!TryGetCachedNovelOverlayTranslation(source, out string translated))
                {
                    ResolveMachineTranslation(source);
                    continue;
                }

                var inner = wrapper._balloon;
                if (inner == null
                    || !_balloonTracker.TryRefresh(
                        model,
                        Config.Translation.Value,
                        wrapper.IsEndMessage,
                        translated,
                        out string updated
                    ))
                    continue;

                string expanded = ExpandUserPlaceholder(updated, GetDisplayUserName());
                inner.SetInitMessage(expanded, data.WindowType, data.FontType);
                inner.AllLetter();
                inner.SetBalloonSize();
            }
            catch (System.Exception e)
            {
                Logger.Warn($"RefreshNovelOverlays (balloon) failed: {e.Message}");
                if (model != null)
                    _balloonTracker.Remove(model);
                _activeBalloons.RemoveAt(i);
            }
        }

        if (_centerMessageModel == null
            || _centerMessageData == null
            || !_centerTracker.TryGetSource(0, out string centerSource))
            return;

        try
        {
            var view = _centerMessageModel._messageTextView;
            var component = view?._messageTextComponent;
            if (!_centerMessageModel.IsShow || component == null || !component.IsUse)
                return;

            if (!TryGetCachedNovelOverlayTranslation(centerSource, out string translated))
            {
                ResolveMachineTranslation(centerSource);
                return;
            }

            if (!_centerTracker.TryRefresh(
                    0,
                    Config.Translation.Value,
                    component.IsEndMessage,
                    translated,
                    out string updatedCenter
                ))
                return;

            _centerMessageData.Message = ExpandUserPlaceholder(updatedCenter, GetDisplayUserName());
            _refreshingOverlay = true;
            try
            {
                component.ResetText();
                component.SetMessageText(component.commonModel, _centerMessageData);
                component.AllLetter();
            }
            finally
            {
                _refreshingOverlay = false;
            }
        }
        catch (System.Exception e)
        {
            Logger.Warn($"RefreshNovelOverlays (center) failed: {e.Message}");
        }
    }

    private static void RefreshNovelChoices()
    {
        if (_selectModel == null || _choiceTracker.Count == 0)
            return;

        try
        {
            if (!_selectModel.IsSelectWait)
                return;

            var buttons = _selectModel._selectComponent?._selectListButtonComponents;
            if (buttons == null)
                return;

            int count = buttons.Count;
            for (int slot = 0; slot < count; slot++)
            {
                if (!_choiceTracker.TryGetSource(slot, out string source))
                    continue;

                if (!TryGetCachedNovelOverlayTranslation(source, out string translated))
                {
                    ResolveMachineTranslation(source);
                    continue;
                }

                var button = buttons[slot];
                if (button?._buttonText == null
                    || !_choiceTracker.TryRefresh(
                        slot,
                        Config.Translation.Value,
                        readyToDisplay: true,
                        translated,
                        out string updated
                    ))
                    continue;

                button.SetButtonText(ExpandUserPlaceholder(updated, GetDisplayUserName()));
            }
        }
        catch (System.Exception e)
        {
            Logger.Warn($"RefreshNovelChoices failed: {e.Message}");
        }
    }

    private static void ClearNovelOverlays()
    {
        _selectModel = null;
        _nextChoiceSlot = 0;
        _choiceTracker.Clear();
        _activeBalloons.Clear();
        _balloonTracker.Clear();
        _centerMessageModel = null;
        _centerMessageData = null;
        _centerTracker.Clear();
    }



    private static string ResolveMetadataText(
        System.Collections.Generic.Dictionary<string, string> primaryTable,
        string category,
        string value
    )
    {
        if (primaryTable != null
            && primaryTable.TryGetValue(value, out string direct)
            && !string.IsNullOrEmpty(direct))
            return direct;

        string processed = TextTranslator.Process(category, value);
        return string.Equals(value, processed, System.StringComparison.Ordinal)
            ? MachineTranslator.Handle(category, processed)
            : processed;
    }

    private static string ResolveMachineTranslation(string source)
    {
        if (!Config.Translation.Value)
            return source;
        return MachineTranslator.Handle(TextClassifier.Dialogue, source);
    }
}
