#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AbyssMod.Services;
using BepInEx.Unity.IL2CPP.Hook;
using Cysharp.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using Il2CppSystem.Threading;
using Project.Api;
using Project.Ingame.Disaster;
using Project.Ingame.Exploration;

namespace AbyssMod.Patches;

/// <summary>
/// Intercepts StartQuestAsync on the four battle API wrappers using Windows x64 native ABI
/// detours. Harmony's Il2CppDetourMethodPatcher misboxes the inline 8-byte CancellationToken
/// argument on 64-bit Windows, corrupting m_source and crashing inside il2cpp_runtime_invoke.
/// </summary>
public static unsafe class BattleSessionAutoSLPatch
{
    private const int ExpectedUniTaskResultSize = 24;

    private const string ExplorationStartQuestMethod =
        "Project_Ingame_Exploration_IExplorationQuestAPIService_StartQuestAsync";
    private const string DisasterStartQuestMethod =
        "Project_Ingame_Disaster_IDisasterQuestAPIService_StartQuestAsync";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr StartQuestAsyncDelegate(
        IntPtr resultBuffer,
        IntPtr instancePtr,
        IntPtr cancellationTokenSourcePtr,
        IntPtr methodInfo
    );

    internal delegate UniTask<BattleSessionStatusResponseEntity>? WrapHandler(
        IntPtr instancePtr,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct
    );

    internal readonly struct TargetDefinition
    {
        internal TargetDefinition(
            string siteLabel,
            Type declaringType,
            string methodName,
            WrapHandler wrap
        )
        {
            SiteLabel = siteLabel;
            DeclaringType = declaringType;
            MethodName = methodName;
            Wrap = wrap;
        }

        internal string SiteLabel { get; }
        internal Type DeclaringType { get; }
        internal string MethodName { get; }
        internal WrapHandler Wrap { get; }
    }

    internal readonly struct PreparedPlan
    {
        internal PreparedPlan(
            IntPtr ctClassPtr,
            IntPtr uniTaskClassPtr,
            IReadOnlyList<(TargetDefinition Target, IntPtr MethodPointer)> entries
        )
        {
            CtClassPtr = ctClassPtr;
            UniTaskClassPtr = uniTaskClassPtr;
            Entries = entries;
        }

        internal IntPtr CtClassPtr { get; }
        internal IntPtr UniTaskClassPtr { get; }
        internal IReadOnlyList<(TargetDefinition Target, IntPtr MethodPointer)> Entries { get; }
    }

    private static readonly TargetDefinition[] Targets =
    {
        new(
            "ExplorationPreserve#1",
            typeof(ExplorationQuestPreserveAPIService),
            ExplorationStartQuestMethod,
            WrapExplorationPreserve
        ),
        new(
            "ExplorationResume#2",
            typeof(ResumedQuestAPIService),
            ExplorationStartQuestMethod,
            WrapExplorationResume
        ),
        new(
            "DisasterPreserve#3",
            typeof(DisasterQuestPreserveAPIService),
            DisasterStartQuestMethod,
            WrapDisasterPreserve
        ),
        new(
            "DisasterResume#4",
            typeof(ResumedDisasterQuestAPIService),
            DisasterStartQuestMethod,
            WrapDisasterResume
        ),
    };

    private static readonly List<DetourSlot> Slots = new();
    private static IntPtr _ctClassPtr;
    private static IntPtr _uniTaskClassPtr;

    internal static IReadOnlyList<PatchPreflightPolicy.PatchTargetSpec> TargetSpecs { get; } =
        Targets
            .Select(target => new PatchPreflightPolicy.PatchTargetSpec(
                nameof(BattleSessionAutoSLPatch),
                target.SiteLabel,
                target.DeclaringType.FullName!,
                target.MethodName,
                new[] { typeof(CancellationToken) }
            ))
            .ToArray();

    internal static PreparedPlan Prepare()
    {
        IntPtr ctClassPtr =
            NativeDetourHelper.RequireWindowsX64CancellationTokenClass("BattleSessionAutoSL");
        IntPtr uniTaskClassPtr =
            Il2CppClassPointerStore<UniTask<BattleSessionStatusResponseEntity>>.NativeClassPtr;
        uint align = 0;
        int uniTaskSize = uniTaskClassPtr != IntPtr.Zero
            ? IL2CPP.il2cpp_class_value_size(uniTaskClassPtr, ref align)
            : 0;
        if (uniTaskSize != ExpectedUniTaskResultSize)
        {
            throw new NotSupportedException(
                $"Unexpected StartQuestAsync native ABI size: UniTask={uniTaskSize}."
            );
        }

        var entries = new List<(TargetDefinition Target, IntPtr MethodPointer)>(Targets.Length);
        foreach (TargetDefinition target in Targets)
        {
            IntPtr methodPointer = NativeDetourHelper.ResolveMethodPointer(
                target.DeclaringType,
                target.MethodName,
                new[] { typeof(CancellationToken) },
                typeof(UniTask<BattleSessionStatusResponseEntity>)
            );
            entries.Add((target, methodPointer));
        }

        return new PreparedPlan(ctClassPtr, uniTaskClassPtr, entries);
    }

    internal static void Install(PreparedPlan plan)
    {
        if (Slots.Count == Targets.Length)
            return;

        _ctClassPtr = plan.CtClassPtr;
        _uniTaskClassPtr = plan.UniTaskClassPtr;

        var applied = new List<DetourSlot>(plan.Entries.Count);
        try
        {
            foreach ((TargetDefinition target, IntPtr methodPointer) in plan.Entries)
            {
                var slot = new DetourSlot(
                    $"{target.DeclaringType.Name}.{target.MethodName}",
                    target.Wrap
                );
                slot.Apply(methodPointer);
                applied.Add(slot);
            }
        }
        catch
        {
            for (int i = applied.Count - 1; i >= 0; i--)
                applied[i].Dispose();
            throw;
        }

        Slots.AddRange(applied);
    }

    private static UniTask<BattleSessionStatusResponseEntity>? WrapExplorationPreserve(
        IntPtr instancePtr,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct
    )
    {
        ExplorationQuestPreserveAPIService? instance =
            Il2CppObjectPool.Get<ExplorationQuestPreserveAPIService>(instancePtr);
        if (instance?._apiService == null)
            return null;

        // StartDungeon awaits this wrapper immediately before InitModelsForDungeon.
        // Retries use the underlying service so they do not recursively re-enter this detour.
        NetherAPIService? netherApiService = instance._apiService.TryCast<NetherAPIService>();
        if (netherApiService != null)
        {
            Logger.Info(
                "[F11][NetherAutoSL] pre-model response intercepted; source=preserved"
            );
            return BattleSessionAutoSL.RunNether(
                instance._apiService,
                netherApiService,
                initial,
                ct,
                "preserved"
            );
        }

        bool isIdleExploration =
            instance._apiService.TryCast<EncounterQuestAPIService>() != null;
        if (!BattleSessionAutoSLRoutingPolicy.ShouldInterceptExploration(isIdleExploration))
            return null;

        Logger.Info(
            "[F11][BattleAutoSL] pre-model response intercepted; "
                + $"mode={(isIdleExploration ? "idle-exploration" : "exploration")}, "
                + "source=preserved"
        );
        return BattleSessionAutoSL.RunExploration(
            instance._apiService,
            initial,
            ct,
            "preserved"
        );
    }

    private static UniTask<BattleSessionStatusResponseEntity>? WrapExplorationResume(
        IntPtr instancePtr,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct
    )
    {
        ResumedQuestAPIService? instance =
            Il2CppObjectPool.Get<ResumedQuestAPIService>(instancePtr);
        if (instance?._apiService == null)
            return null;

        NetherAPIService? netherApiService = instance._apiService.TryCast<NetherAPIService>();
        if (netherApiService != null)
        {
            Logger.Info(
                "[F11][NetherAutoSL] pre-model response intercepted; source=resumed"
            );
            return BattleSessionAutoSL.RunNether(
                instance._apiService,
                netherApiService,
                initial,
                ct,
                "resumed"
            );
        }

        bool isIdleExploration =
            instance._apiService.TryCast<EncounterQuestAPIService>() != null;
        if (!BattleSessionAutoSLRoutingPolicy.ShouldInterceptExploration(isIdleExploration))
            return null;

        Logger.Info(
            "[F11][BattleAutoSL] pre-model response intercepted; "
                + $"mode={(isIdleExploration ? "idle-exploration" : "exploration")}, "
                + "source=resumed"
        );
        return BattleSessionAutoSL.RunExploration(
            instance._apiService,
            initial,
            ct,
            "resumed"
        );
    }

    private static UniTask<BattleSessionStatusResponseEntity>? WrapDisasterPreserve(
        IntPtr instancePtr,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct
    )
    {
        DisasterQuestPreserveAPIService? instance =
            Il2CppObjectPool.Get<DisasterQuestPreserveAPIService>(instancePtr);
        if (instance?._apiService == null)
            return null;

        Logger.Info(
            "[F11][BattleAutoSL] pre-model response intercepted; "
                + "mode=disaster, source=preserved"
        );
        return BattleSessionAutoSL.RunDisaster(
            instance._apiService,
            initial,
            ct,
            "preserved"
        );
    }

    private static UniTask<BattleSessionStatusResponseEntity>? WrapDisasterResume(
        IntPtr instancePtr,
        UniTask<BattleSessionStatusResponseEntity> initial,
        CancellationToken ct
    )
    {
        ResumedDisasterQuestAPIService? instance =
            Il2CppObjectPool.Get<ResumedDisasterQuestAPIService>(instancePtr);
        if (instance?._apiService == null)
            return null;

        Logger.Info(
            "[F11][BattleAutoSL] pre-model response intercepted; "
                + "mode=disaster, source=resumed"
        );
        return BattleSessionAutoSL.RunDisaster(
            instance._apiService,
            initial,
            ct,
            "resumed"
        );
    }

    private sealed class DetourSlot : IDisposable
    {
        private const string PostObserverKeyPrefix =
            "DotAbyss.NativeDetour.StartQuestAsync.PostObservers.";

        private readonly string _label;
        private readonly WrapHandler _wrap;
        private readonly StartQuestAsyncDelegate _callback;
        private readonly List<Action<IntPtr, IntPtr>> _postObservers = new();
        private string? _observerKey;
        private INativeDetour? _detour;
        private StartQuestAsyncDelegate? _trampoline;

        internal DetourSlot(string label, WrapHandler wrap)
        {
            _label = label;
            _wrap = wrap;
            _callback = Invoke;
        }

        internal void Apply(IntPtr methodPointer)
        {
            _detour = INativeDetour.CreateAndApply(methodPointer, _callback, out _trampoline);
            _observerKey = PostObserverKeyPrefix + methodPointer.ToInt64().ToString("X16");
            AppDomain.CurrentDomain.SetData(_observerKey, _postObservers);
        }

        public void Dispose()
        {
            if (_observerKey != null)
            {
                AppDomain.CurrentDomain.SetData(_observerKey, null);
                _observerKey = null;
            }

            _detour?.Dispose();
            _detour = null;
            _trampoline = null;
        }

        private IntPtr Invoke(
            IntPtr resultBuffer,
            IntPtr instancePtr,
            IntPtr cancellationTokenSourcePtr,
            IntPtr methodInfo
        )
        {
            StartQuestAsyncDelegate? trampoline = _trampoline;
            if (trampoline == null)
                return resultBuffer;

            IntPtr returned = trampoline(
                resultBuffer,
                instancePtr,
                cancellationTokenSourcePtr,
                methodInfo
            );
            if (returned == IntPtr.Zero || instancePtr == IntPtr.Zero)
                return returned;

            try
            {
                if (Config.BattleSessionAutoSL.Value)
                {
                    IntPtr boxedTask = IL2CPP.il2cpp_value_box(_uniTaskClassPtr, returned);
                    if (boxedTask != IntPtr.Zero)
                    {
                        IntPtr rawToken = cancellationTokenSourcePtr;
                        IntPtr boxedToken = IL2CPP.il2cpp_value_box(_ctClassPtr, (IntPtr)(&rawToken));
                        if (boxedToken != IntPtr.Zero)
                        {
                            var initial =
                                new UniTask<BattleSessionStatusResponseEntity>(boxedTask);
                            var ct = new CancellationToken(boxedToken);
                            UniTask<BattleSessionStatusResponseEntity>? wrapped = _wrap(
                                instancePtr,
                                initial,
                                ct
                            );
                            if (wrapped != null)
                            {
                                IntPtr wrappedPtr = IL2CPP.Il2CppObjectBaseToPtrNotNull(wrapped);
                                IntPtr unboxedWrapped = IL2CPP.il2cpp_object_unbox(wrappedPtr);
                                Buffer.MemoryCopy(
                                    unboxedWrapped.ToPointer(),
                                    returned.ToPointer(),
                                    ExpectedUniTaskResultSize,
                                    ExpectedUniTaskResultSize
                                );
                                GC.KeepAlive(wrapped);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[F11][BattleAutoSL] native detour failed ({_label}): {ex}");
            }

            NotifyPostObservers(returned, instancePtr);
            return returned;
        }

        private void NotifyPostObservers(IntPtr returned, IntPtr instancePtr)
        {
            Action<IntPtr, IntPtr>[]? snapshot = null;
            lock (_postObservers)
            {
                if (_postObservers.Count > 0)
                    snapshot = _postObservers.ToArray();
            }

            if (snapshot == null)
                return;

            foreach (Action<IntPtr, IntPtr> observer in snapshot)
            {
                try
                {
                    observer(returned, instancePtr);
                }
                catch (Exception ex)
                {
                    Logger.Error(
                        $"[F11][BattleAutoSL] post-observer failed ({_label}): {ex}"
                    );
                }
            }
        }
    }
}
