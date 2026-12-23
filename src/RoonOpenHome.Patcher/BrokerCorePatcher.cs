using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RoonOpenHome.Patcher;

public sealed record PatchStatus(
    bool Exists,
    bool IsPatched,
    string? PatchVersion,
    bool HasBackup,
    string BrokerCorePath,
    string BackupPath);

public sealed record PatchResult(
    bool Changed,
    bool AlreadyPatched,
    string Message);

/// <summary>
/// Idempotent, architecture-independent ECMA-335 IL weaver that injects 9 minimal hook calls
/// into Roon.Broker.Core.dll delegating all OpenHome logic to RoonOpenHome.Runtime.Hooks.HookBridge.
/// </summary>
public static class BrokerCorePatcher
{
    public const string CurrentPatchVersion = "1.0";
    private const string MarkerNamespace = "RoonOpenHome";
    private const string MarkerTypeName = "__PatchMarker";
    private const string RuntimeAssemblyName = "RoonOpenHome.Runtime";
    private const string HookBridgeTypeName = "RoonOpenHome.Hooks.HookBridge";
    private const string BackupSuffix = ".roon-openhome.orig";

    public static PatchStatus GetStatus(string applianceDir)
    {
        string corePath = Path.Combine(applianceDir, "Roon.Broker.Core.dll");
        string backupPath = corePath + BackupSuffix;

        if (!File.Exists(corePath))
        {
            return new PatchStatus(false, false, null, File.Exists(backupPath), corePath, backupPath);
        }

        try
        {
            using var module = ModuleDefinition.ReadModule(corePath, new ReaderParameters { ReadSymbols = false });
            TypeDefinition? marker = module.GetType(MarkerNamespace, MarkerTypeName);
            if (marker != null)
            {
                string? ver = marker.Fields
                    .FirstOrDefault(f => f.Name == "Version" && f.HasConstant)?
                    .Constant as string;
                return new PatchStatus(true, true, ver ?? "unknown", File.Exists(backupPath), corePath, backupPath);
            }
            return new PatchStatus(true, false, null, File.Exists(backupPath), corePath, backupPath);
        }
        catch
        {
            return new PatchStatus(true, false, null, File.Exists(backupPath), corePath, backupPath);
        }
    }

    public static PatchResult EnsurePatched(string applianceDir, string runtimeDir, bool forceRepatch = false)
    {
        PatchStatus status = GetStatus(applianceDir);
        if (!status.Exists)
        {
            throw new FileNotFoundException($"Roon.Broker.Core.dll not found in '{applianceDir}'.", status.BrokerCorePath);
        }

        if (status.IsPatched && status.PatchVersion == CurrentPatchVersion && !forceRepatch)
        {
            return new PatchResult(false, true, $"Roon.Broker.Core.dll is already patched (version {status.PatchVersion}).");
        }

        string runtimeDll = Path.Combine(runtimeDir, RuntimeAssemblyName + ".dll");
        if (!File.Exists(runtimeDll))
        {
            throw new FileNotFoundException($"RoonOpenHome.Runtime.dll not found in '{runtimeDir}'.", runtimeDll);
        }

        string sourceDllToPatch;
        if (status.IsPatched)
        {
            if (!status.HasBackup)
            {
                throw new InvalidOperationException(
                    $"Roon.Broker.Core.dll is already patched (version {status.PatchVersion}) but backup '{status.BackupPath}' is missing.");
            }
            sourceDllToPatch = status.BackupPath;
        }
        else
        {
            // Fresh stock Roon.Broker.Core.dll (initial install or post-Roon auto-update): save clean .orig backup!
            string backupTmp = status.BackupPath + ".tmp";
            File.Copy(status.BrokerCorePath, backupTmp, overwrite: true);
            File.Move(backupTmp, status.BackupPath, overwrite: true);
            sourceDllToPatch = status.BackupPath;
        }

        string origSha = ComputeSha256(sourceDllToPatch);
        string patchedTmp = status.BrokerCorePath + ".roon-openhome.tmp";

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(applianceDir);
        resolver.AddSearchDirectory(runtimeDir);

        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false,
            ReadingMode = ReadingMode.Immediate
        };

        using (AssemblyDefinition runtimeAsm = AssemblyDefinition.ReadAssembly(runtimeDll, readerParams))
        using (AssemblyDefinition coreAsm = AssemblyDefinition.ReadAssembly(sourceDllToPatch, readerParams))
        {
            ModuleDefinition coreMod = coreAsm.MainModule;
            TypeDefinition hookBridgeType = runtimeAsm.MainModule.GetType(HookBridgeTypeName)
                ?? throw new InvalidOperationException($"Type '{HookBridgeTypeName}' not found in '{runtimeDll}'.");

            MethodReference ImportHook(string methodName, int paramCount)
            {
                MethodDefinition m = hookBridgeType.Methods.FirstOrDefault(
                    x => x.Name == methodName && x.IsStatic && x.Parameters.Count == paramCount)
                    ?? throw new MissingMethodException(HookBridgeTypeName, $"{methodName}({paramCount} args)");
                return coreMod.ImportReference(m);
            }

            // Detect Roon 2.76+ (Roon.Broker.Transport) vs legacy 2.6x (Sooloos.Broker.Transport)
            string transportNs = coreMod.GetType("Roon.Broker.Transport.SongcastDirect") != null
                ? "Roon.Broker.Transport"
                : "Sooloos.Broker.Transport";

            // 1-3. SongcastDirect discovery lifecycle
            TypeDefinition scdType = RequireType(coreMod, $"{transportNs}.SongcastDirect");
            WeaveVoidBeforeReturns(RequireMethod(scdType, "ReInit", 0), ImportHook("OnSongcastDirectReInit", 1));
            WeaveVoidPrefix(RequireMethod(scdType, "Refresh", 0), ImportHook("OnSongcastDirectRefresh", 1));
            WeaveVoidPrefix(RequireMethod(scdType, "Dispose", 0), ImportHook("OnSongcastDirectDispose", 1));

            // 4-6. SongcastDirectDevice OpenHome initialization, capabilities, and disposal
            TypeDefinition scdDevType = RequireType(coreMod, $"{transportNs}.SongcastDirectDevice");
            WeaveBoolShortCircuitPrefix(
                RequireMethod(scdDevType, "Initialize", 1),
                ImportHook("TryInitializeOpenHomeDevice", 2),
                argCount: 2);
            WeaveObjectOverridePrefix(
                RequireMethod(scdDevType, "get_SupportedFormats", 0),
                ImportHook("TryGetOpenHomeSupportedFormats", 1),
                argCount: 1);
            WeaveVoidPrefix(RequireMethod(scdDevType, "Dispose", 0), ImportHook("OnSongcastDirectDeviceDispose", 1));

            // 7. Module._AddSongcastDirectEndpoint -> OpenHomeEndpointIntegration
            TypeDefinition moduleType = RequireType(coreMod, $"{transportNs}.Module");
            WeaveBoolShortCircuitPrefix(
                RequireMethod(moduleType, "_AddSongcastDirectEndpoint", 1),
                ImportHook("TryAddOpenHomeEndpoint", 2),
                argCount: 2);

            // 8-9. ZonePlayerFactory.Create & CanLink -> OpenHomePlaylistZonePlayer
            TypeDefinition zpFactoryType = RequireType(coreMod, $"{transportNs}.ZonePlayerFactory");
            WeaveObjectOverridePrefix(
                RequireMethod(zpFactoryType, "Create", 2),
                ImportHook("TryCreateOpenHomeZonePlayer", 2),
                argCount: 2);

            string endpointTypeName = $"{transportNs}.Endpoint";
            MethodDefinition canLinkInternal = zpFactoryType.Methods.FirstOrDefault(
                m => m.Name == "CanLink" &&
                     m.Parameters.Count == 2 &&
                     m.Parameters[0].ParameterType.FullName == endpointTypeName)
                ?? throw new MissingMethodException("ZonePlayerFactory", $"CanLink({endpointTypeName}, {endpointTypeName})");

            WeaveBoolReturnFalsePrefix(
                canLinkInternal,
                ImportHook("IsOpenHomeLinkingBlocked", 2),
                argCount: 2);

            // Stamp idempotency marker type into Roon.Broker.Core
            StampMarkerType(coreMod, origSha);

            coreAsm.Write(patchedTmp);
        }

        File.Move(patchedTmp, status.BrokerCorePath, overwrite: true);
        return new PatchResult(true, false, $"Patched '{status.BrokerCorePath}' successfully (version {CurrentPatchVersion}, backup saved to '{status.BackupPath}').");
    }

    public static PatchResult Restore(string applianceDir)
    {
        PatchStatus status = GetStatus(applianceDir);
        if (!status.HasBackup)
        {
            if (!status.IsPatched)
            {
                return new PatchResult(false, false, "Roon.Broker.Core.dll is not patched and no backup exists; nothing to restore.");
            }
            throw new FileNotFoundException($"Cannot restore: backup '{status.BackupPath}' not found.", status.BackupPath);
        }

        string tmp = status.BrokerCorePath + ".restore.tmp";
        File.Copy(status.BackupPath, tmp, overwrite: true);
        File.Move(tmp, status.BrokerCorePath, overwrite: true);
        File.Delete(status.BackupPath);
        return new PatchResult(true, false, $"Restored original '{status.BrokerCorePath}' from backup.");
    }

    // ---- IL Weaving Primitives ----

    private static void WeaveVoidPrefix(MethodDefinition method, MethodReference hook)
    {
        ExpandShortBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction first = method.Body.Instructions[0];

        Instruction ldThis = il.Create(OpCodes.Ldarg_0);
        Instruction call = il.Create(OpCodes.Call, hook);

        il.InsertBefore(first, ldThis);
        il.InsertBefore(first, call);
        RetargetExceptionStarts(method.Body, first, ldThis);
    }

    private static void WeaveVoidBeforeReturns(MethodDefinition method, MethodReference hook)
    {
        ExpandShortBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        List<Instruction> rets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();

        foreach (Instruction ret in rets)
        {
            // Mutate the original Ret in place to ldarg.0 so any branch targeting that Ret now invokes the hook!
            ret.OpCode = OpCodes.Ldarg_0;
            ret.Operand = null;

            Instruction call = il.Create(OpCodes.Call, hook);
            Instruction newRet = il.Create(OpCodes.Ret);
            il.InsertAfter(ret, call);
            il.InsertAfter(call, newRet);
        }
    }

    private static void WeaveBoolShortCircuitPrefix(MethodDefinition method, MethodReference hook, int argCount)
    {
        ExpandShortBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction first = method.Body.Instructions[0];

        var prefix = new List<Instruction>();
        for (int i = 0; i < argCount; i++)
        {
            prefix.Add(CreateLdarg(il, i));
        }
        prefix.Add(il.Create(OpCodes.Call, hook));
        prefix.Add(il.Create(OpCodes.Brfalse, first));
        prefix.Add(il.Create(OpCodes.Ret));

        foreach (Instruction ins in prefix)
        {
            il.InsertBefore(first, ins);
        }
        RetargetExceptionStarts(method.Body, first, prefix[0]);
    }

    private static void WeaveBoolReturnFalsePrefix(MethodDefinition method, MethodReference hook, int argCount)
    {
        ExpandShortBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction first = method.Body.Instructions[0];

        var prefix = new List<Instruction>();
        for (int i = 0; i < argCount; i++)
        {
            prefix.Add(CreateLdarg(il, i));
        }
        prefix.Add(il.Create(OpCodes.Call, hook));
        prefix.Add(il.Create(OpCodes.Brfalse, first));
        prefix.Add(il.Create(OpCodes.Ldc_I4_0));
        prefix.Add(il.Create(OpCodes.Ret));

        foreach (Instruction ins in prefix)
        {
            il.InsertBefore(first, ins);
        }
        RetargetExceptionStarts(method.Body, first, prefix[0]);
    }

    private static void WeaveObjectOverridePrefix(MethodDefinition method, MethodReference hook, int argCount)
    {
        ExpandShortBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction first = method.Body.Instructions[0];

        Instruction popAndContinue = il.Create(OpCodes.Pop);
        var prefix = new List<Instruction>();
        for (int i = 0; i < argCount; i++)
        {
            prefix.Add(CreateLdarg(il, i));
        }
        prefix.Add(il.Create(OpCodes.Call, hook));
        prefix.Add(il.Create(OpCodes.Dup));
        prefix.Add(il.Create(OpCodes.Brfalse, popAndContinue));
        prefix.Add(il.Create(OpCodes.Castclass, method.ReturnType));
        prefix.Add(il.Create(OpCodes.Ret));
        prefix.Add(popAndContinue);

        foreach (Instruction ins in prefix)
        {
            il.InsertBefore(first, ins);
        }
        RetargetExceptionStarts(method.Body, first, prefix[0]);
    }

    private static Instruction CreateLdarg(ILProcessor il, int index) => index switch
    {
        0 => il.Create(OpCodes.Ldarg_0),
        1 => il.Create(OpCodes.Ldarg_1),
        2 => il.Create(OpCodes.Ldarg_2),
        3 => il.Create(OpCodes.Ldarg_3),
        _ => il.Create(OpCodes.Ldarg, index)
    };

    private static void ExpandShortBranches(MethodBody body)
    {
        foreach (Instruction ins in body.Instructions)
        {
            OpCode op = ins.OpCode;
            if (op == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
            else if (op == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
            else if (op == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
            else if (op == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
            else if (op == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
            else if (op == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
            else if (op == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
            else if (op == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
            else if (op == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
            else if (op == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
            else if (op == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
            else if (op == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
            else if (op == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
            else if (op == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
        }
    }

    private static void RetargetExceptionStarts(MethodBody body, Instruction oldFirst, Instruction newFirst)
    {
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == oldFirst) eh.TryStart = newFirst;
            if (eh.HandlerStart == oldFirst) eh.HandlerStart = newFirst;
            if (eh.FilterStart == oldFirst) eh.FilterStart = newFirst;
        }
    }

    private static void StampMarkerType(ModuleDefinition mod, string origSha256)
    {
        TypeDefinition? existing = mod.GetType(MarkerNamespace, MarkerTypeName);
        if (existing != null)
        {
            mod.Types.Remove(existing);
        }

        var marker = new TypeDefinition(
            MarkerNamespace,
            MarkerTypeName,
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
            mod.TypeSystem.Object);

        var verField = new FieldDefinition(
            "Version",
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal,
            mod.TypeSystem.String)
        {
            Constant = CurrentPatchVersion
        };

        var shaField = new FieldDefinition(
            "OriginalSha256",
            FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal,
            mod.TypeSystem.String)
        {
            Constant = origSha256
        };

        marker.Fields.Add(verField);
        marker.Fields.Add(shaField);
        mod.Types.Add(marker);
    }

    private static TypeDefinition RequireType(ModuleDefinition mod, string fullName)
    {
        return mod.GetType(fullName)
               ?? throw new InvalidOperationException($"Target type '{fullName}' not found in Roon.Broker.Core.dll.");
    }

    private static MethodDefinition RequireMethod(TypeDefinition type, string name, int paramCount)
    {
        return type.Methods.FirstOrDefault(m => m.Name == name && m.Parameters.Count == paramCount)
               ?? throw new MissingMethodException(type.FullName, $"{name}({paramCount} params)");
    }

    private static string ComputeSha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
