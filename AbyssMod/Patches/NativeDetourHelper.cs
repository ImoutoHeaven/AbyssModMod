#nullable enable

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Startup;
using Il2CppSystem.Threading;

namespace AbyssMod.Patches;

/// <summary>
/// Shared Windows x64 IL2CPP native ABI validation and pointer resolution for methods taking
/// an inline 8-byte CancellationToken (which Harmony's Il2CppDetourMethodPatcher misboxes).
/// </summary>
internal static unsafe class NativeDetourHelper
{
    internal const int ExpectedCancellationTokenSize = 8;

    internal static IntPtr RequireWindowsX64CancellationTokenClass(string featureName)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException(
                $"{featureName} native ABI detour requires Windows x64."
            );
        }

        IntPtr ctClassPtr = Il2CppClassPointerStore<CancellationToken>.NativeClassPtr;
        uint align = 0;
        int ctSize = ctClassPtr != IntPtr.Zero
            ? IL2CPP.il2cpp_class_value_size(ctClassPtr, ref align)
            : 0;
        if (ctSize != ExpectedCancellationTokenSize)
        {
            throw new NotSupportedException(
                $"Unexpected {featureName} native ABI size: CancellationToken={ctSize}."
            );
        }

        return ctClassPtr;
    }

    internal static IntPtr ResolveMethodPointer(
        Type declaringType,
        string methodName,
        Type[] parameterTypes,
        Type expectedReturnType
    )
    {
        MethodInfo method =
            AccessTools.Method(declaringType, methodName, parameterTypes)
            ?? throw new MissingMethodException(declaringType.FullName, methodName);
        if (method.ReturnType != expectedReturnType)
        {
            throw new InvalidOperationException(
                $"Unexpected return type {method.ReturnType.FullName} for {declaringType.FullName}.{methodName}."
            );
        }

        FieldInfo methodInfoPtrField =
            Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method)
            ?? throw new MissingFieldException(
                declaringType.FullName,
                "NativeMethodInfoPtr_" + methodName
            );
        IntPtr methodInfoPtr = (IntPtr)(methodInfoPtrField.GetValue(null) ?? IntPtr.Zero);
        if (methodInfoPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Null native MethodInfo pointer for {declaringType.FullName}.{methodName}."
            );
        }

        IntPtr methodPointer =
            UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPtr).MethodPointer;
        if (methodPointer == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Null native MethodPointer for {declaringType.FullName}.{methodName}."
            );
        }

        return methodPointer;
    }
}
