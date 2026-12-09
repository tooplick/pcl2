using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class McDownloadPatch
{
    static ModuleDefinition mod;
    static Action<string> log;
    static string dependencyDirectory;

    public static void SetDependencyDirectory(string directory)
    {
        dependencyDirectory = directory;
    }

    // 已打补丁的文件带有注入的标记成员名（元数据 #Strings 堆以 UTF-8 存储）,
    // 直接扫描原始字节即可识别，无需完整解析程序集。
    static readonly string[] PatchMarkers =
    {
        "PclPatchPendingPackFile",
        "PclPatchModpackInstallWorker",
        "PclPatchDevKeyBypass",
    };

    // 供 UI 在打补丁前调用：识别出已处理过的文件时直接提示，不再进入补丁流程
    // （补丁本身靠模式匹配失败保证不会二次修改，这里只是给出更友好的结果）。
    public static bool IsAlreadyPatched(string src)
    {
        if (string.IsNullOrWhiteSpace(src)) throw new ArgumentException("请选择输入 exe。", "src");
        byte[] data = System.IO.File.ReadAllBytes(src);
        foreach (var marker in PatchMarkers)
        {
            if (IndexOfAscii(data, marker) >= 0) return true;
        }
        return false;
    }

    static int IndexOfAscii(byte[] data, string text)
    {
        int n = data.Length, m = text.Length;
        if (m == 0 || n < m) return -1;
        byte first = (byte)text[0];
        for (int i = 0; i <= n - m; i++)
        {
            if (data[i] != first) continue;
            bool match = true;
            for (int j = 1; j < m; j++)
            {
                if (data[i + j] != (byte)text[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    public static void ApplyPatch(string src, string dst, Action<string> logMessage)
    {
        if (string.IsNullOrWhiteSpace(src)) throw new ArgumentException("请选择输入 exe。", "src");
        if (string.IsNullOrWhiteSpace(dst)) throw new ArgumentException("请指定输出 exe。", "dst");
        log = logMessage ?? delegate { };

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(src)));
        if (!string.IsNullOrEmpty(dependencyDirectory)) resolver.AddSearchDirectory(dependencyDirectory);
        var asm = AssemblyDefinition.ReadAssembly(src, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        mod = asm.MainModule;

        Version sourceVersion = asm.Name.Version;
        if (sourceVersion < new Version(2, 99, 0, 0))
            throw new InvalidOperationException("该版本不需要应用下载限制补丁。");

        Log("[版本] PCL " + sourceVersion);
        ApplyVersionStrategy(sourceVersion);

        string resDir = ExtractEmbeddedAssemblies();
        if (resDir != null) resolver.AddSearchDirectory(resDir);

        asm.Write(dst);
        Log("[完成] 已写入补丁副本：" + dst);
    }

    // 版本策略登记表：门槛版本 → 策略方法。匹配时取 MinVersion 不高于源版本的最新一条；
    // 未适配的新版本自动沿用最近的旧策略（AGENTS.md「补丁版本策略」约束），
    // IL 结构不兼容时各 Patch* 方法因模式匹配失败而中止，不会写出文件。
    private static readonly (Version MinVersion, Action Strategy)[] VersionStrategies =
    {
        (new Version(2, 99, 0, 0), PatchRestrictedBuild299),
        // 2.99.0.1 在五个补丁点的 IL 结构与 2.99.0.0 完全一致（仅提示文案变化），
        // 命中上一条基线即可；2.99.1.0 起受限入口改为 HasDeveloperKey 运行时守卫。
        (new Version(2, 99, 1, 0), PatchRestrictedBuild2991),
    };

    static void ApplyVersionStrategy(Version version)
    {
        (Version, Action)? selected = null;
        foreach (var entry in VersionStrategies)
        {
            if (version < entry.MinVersion) continue;
            if (selected == null || entry.MinVersion > selected.Value.Item1)
                selected = entry;
        }
        if (selected == null)
            throw new InvalidOperationException("尚未适配 PCL " + version + " 的补丁策略。");
        Log("[策略] 采用 " + selected.Value.Item1 + " 基线策略");
        selected.Value.Item2();
    }

    static void PatchRestrictedBuild299()
    {
        PatchLoaderInit();
        Log("[完成] PageDownloadInstall::LoaderInit");

        PatchModifyVisibility();
        Log("[完成] PageDownloadModify::LoadInstanceFinished");

        PatchModpackDispatch();
        Log("[完成] ModModpack::ModpackInstall(String,String,String)");

        PatchModpackInstallDialog();
        Log("[完成] ModModpack::ModpackInstall()");

        PatchResourceDetailInstall();
        Log("[完成] PageDownloadResourceDetail::InitializeStackResourceVersions");
    }

    // ---------------- 2.99.1.x 策略 ----------------
    // 2.99.1.0 起，官方不再从 IL 中删除受限功能，而是给完整实现加运行时守卫：
    // 每个受限入口均以 `call ModSecret::get_HasDeveloperKey(); brcc <分支>` 开头，
    // 无开发者密钥时落入「不再提供下载」的受限分支。五个受限入口与 299 策略一一对应：
    //   1. PageDownloadInstall.LoaderInit —— 真实 DlClientListLoader 分支
    //   2. PageDownloadModify.LoadInstanceFinished —— CardMinecraft 可见性
    //   3. ModModpack.ModpackInstall(String,String,String) —— 整合包 Select Case 分发
    //   4. ModModpack.ModpackInstall() —— 整合包选择对话框
    //   5. PageDownloadResourceDetail.InitializeStackResourceVersions —— 安装按钮
    // 策略：把守卫调用替换为 ldc.i4.1（恒真，栈形状不变），让官方自带的完整实现分支
    // 直接生效，无需像 299 那样重建被删除的代码。（FormMain 中还有第 6 处守卫，
    // 仅影响受限异常的报错方式，不拦截功能，不处理。）

    static void PatchRestrictedBuild2991()
    {
        InjectDevKeyBypassMarker();

        PatchDevKeyGuardLoaderInit();
        Log("[完成] PageDownloadInstall::LoaderInit");

        PatchDevKeyGuardModifyVisibility();
        Log("[完成] PageDownloadModify::LoadInstanceFinished");

        PatchDevKeyGuardModpackDispatch();
        Log("[完成] ModModpack::ModpackInstall(String,String,String)");

        PatchDevKeyGuardModpackDialog();
        Log("[完成] ModModpack::ModpackInstall()");

        PatchDevKeyGuardResourceVersions();
        Log("[完成] PageDownloadResourceDetail::InitializeStackResourceVersions");
    }

    // 本策略不改方法体结构，补丁后 IL 中已无 get_HasDeveloperKey 调用可供二次识别；
    // 注入标记字段（进入 PatchMarkers）供 IsAlreadyPatched 识别已处理文件。
    static void InjectDevKeyBypassMarker()
    {
        FindType("PCL.ModModpack").Fields.Add(new FieldDefinition("PclPatchDevKeyBypass",
            FieldAttributes.Private | FieldAttributes.Static, mod.TypeSystem.String));
    }

    static void Log(string message)
    {
        if (log != null) log(message);
    }

    // ---------------- helpers ----------------

    // PCL embeds its dependency assemblies as .resources blobs; dump them so Cecil
    // can resolve type references while writing the patched module.
    static string ExtractEmbeddedAssemblies()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pclpatch_res");
        try
        {
            if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
            System.IO.Directory.CreateDirectory(dir);
        }
        catch { return null; }

        int n = 0;
        foreach (var res in mod.Resources)
        {
            var er = res as EmbeddedResource;
            if (er == null || !er.Name.EndsWith(".resources", StringComparison.Ordinal)) continue;
            try
            {
                using (var s = er.GetResourceStream())
                using (var rr = new System.Resources.ResourceReader(s))
                {
                    var en = rr.GetEnumerator();
                    while (en.MoveNext())
                    {
                        var bytes = en.Value as byte[];
                        if (bytes == null || bytes.Length < 2 || bytes[0] != 0x4D || bytes[1] != 0x5A) continue;
                        var name = (string)en.Key;
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, name + ".dll"), bytes);
                        n++;
                    }
                }
            }
            catch { }
        }
        Log("[信息] 已提取内嵌依赖程序集：" + n);
        return n > 0 ? dir : null;
    }


    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> ts)
    {
        foreach (var t in ts)
        {
            yield return t;
            if (t.HasNestedTypes)
                foreach (var n in AllTypes(t.NestedTypes)) yield return n;
        }
    }

    static IEnumerable<MethodDefinition> AllMethods()
    {
        return AllTypes(mod.Types).SelectMany(t => t.Methods);
    }

    static TypeDefinition FindType(string fullName)
    {
        var t = AllTypes(mod.Types).FirstOrDefault(x => x.FullName == fullName);
        if (t == null) throw new Exception("type not found: " + fullName);
        return t;
    }

    static MethodDefinition FindMethod(TypeDefinition t, string name, int paramCount)
    {
        var m = t.Methods.FirstOrDefault(x => x.Name == name && x.Parameters.Count == paramCount);
        if (m == null) throw new Exception("method not found: " + t.FullName + "::" + name + "/" + paramCount);
        return m;
    }

    static MethodReference FindMethodRef(string declTypeContains, string name, int paramCount)
    {
        var r = FindMethodRefs(declTypeContains, name, paramCount).FirstOrDefault();
        if (r != null) return r;
        throw new Exception("methodref not found: " + declTypeContains + "::" + name + "/" + paramCount);
    }

    static IEnumerable<MethodReference> FindMethodRefs(string declTypeContains, string name, int paramCount)
    {
        foreach (var m in AllMethods())
        {
            if (!m.HasBody) continue;
            foreach (var i in m.Body.Instructions)
            {
                var mr = i.Operand as MethodReference;
                if (mr == null || mr.Name != name || mr.Parameters.Count != paramCount) continue;
                if (declTypeContains != null && mr.DeclaringType.FullName.IndexOf(declTypeContains, StringComparison.Ordinal) < 0) continue;
                yield return mr;
            }
        }
    }

    static MethodReference MakeMethod(string name, TypeReference ret, TypeReference decl, bool hasThis, params TypeReference[] ps)
    {
        var mr = new MethodReference(name, ret, decl);
        mr.HasThis = hasThis;
        foreach (var p in ps) mr.Parameters.Add(new ParameterDefinition(p));
        return mr;
    }

    // Find an existing `ldstr <filter>; call OneOf::op_Implicit; newobj Nullable::.ctor; call SelectFile`
    // sequence so the injected call reuses references that are known to resolve.
    // The OneOf op_Implicit signature uses the generic parameter (!1) as its argument,
    // so the reference must be reused verbatim — a hand-built System.String signature
    // does not match at JIT time.
    static void ResolveSelectFileFilterRefs(MethodReference selectFile, ref MethodReference filterImplicit, ref MethodReference nullableCtor)
    {
        var targetType = selectFile.Parameters[3].ParameterType.FullName;
        MethodReference fallbackImpl = null, fallbackCtor = null;

        foreach (var m in AllMethods())
        {
            if (!m.HasBody) continue;
            var ins = m.Body.Instructions;
            for (int i = 3; i < ins.Count; i++)
            {
                var call = ins[i].Operand as MethodReference;
                if (call == null || call.Name != "SelectFile" || call.Parameters.Count != 4) continue;

                var nb = ins[i - 1].Operand as MethodReference;
                var impl = ins[i - 2].Operand as MethodReference;
                if (nb == null || nb.Name != ".ctor") continue;
                if (impl == null || impl.Name != "op_Implicit" || impl.Parameters.Count != 1) continue;
                if (nb.DeclaringType.FullName != targetType) continue;

                var pt = impl.Parameters[0].ParameterType;
                var gp = pt as GenericParameter;
                if (gp == null || gp.Position == 1)
                {
                    filterImplicit = impl;
                    nullableCtor = nb;
                    return;
                }
                if (fallbackImpl == null) { fallbackImpl = impl; fallbackCtor = nb; }
            }
        }

        if (fallbackImpl != null)
        {
            filterImplicit = fallbackImpl;
            nullableCtor = fallbackCtor;
            return;
        }

        throw new Exception("no usable SelectFile filter reference found");
    }

    static void RemoveRange(ILProcessor il, IList<Instruction> ins, int start, int end)
    {
        var dead = new List<Instruction>();
        for (int i = start; i <= end; i++) dead.Add(ins[i]);
        foreach (var d in dead) il.Remove(d);
    }

    // ---------------- Patch 1 ----------------
    // PageDownloadInstall.LoaderInit: replace the always-failing "close download" loader
    // with the real DlClientListLoader.

    static void PatchLoaderInit()
    {
        var t = FindType("PCL.PageDownloadInstall");
        var m = FindMethod(t, "LoaderInit", 0);
        var body = m.Body;
        var ins = body.Instructions;
        var il = body.GetILProcessor();

        int start = -1, end = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (start < 0 && mr != null && mr.Name == "get_PanAllBack") start = i + 1;
            if (start >= 0 && ins[i].OpCode.Code == Code.Newobj)
            {
                var c = (MethodReference)ins[i].Operand;
                if (c.DeclaringType.Name.StartsWith("LoaderTask`2")) { end = i; break; }
            }
        }
        if (start < 0 || end < 0) throw new Exception("LoaderInit pattern not found");
        if (ins[start].OpCode.Code != Code.Ldnull) throw new Exception("LoaderInit: expected ldnull at start, got " + ins[start]);

        var src = FindType("PCL.ModDownload");
        var loaderField = src.Fields.FirstOrDefault(f => f.Name == "DlClientListLoader");
        if (loaderField == null) throw new Exception("DlClientListLoader field not found");

        var tail = ins[end + 1];
        RemoveRange(il, ins, start, end);
        var a = Instruction.Create(OpCodes.Ldnull);
        var b = Instruction.Create(OpCodes.Ldsfld, loaderField);
        il.InsertBefore(tail, a);
        il.InsertBefore(tail, b);
    }

    // ---------------- Patch 2 ----------------
    // PageDownloadModify.LoadInstanceFinished: CardMinecraft.Visibility = Collapsed -> Visible

    static void PatchModifyVisibility()
    {
        var t = FindType("PCL.PageDownloadModify");
        var m = FindMethod(t, "LoadInstanceFinished", 1);
        var ins = m.Body.Instructions;

        for (int i = 0; i < ins.Count - 1; i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (mr != null && mr.Name == "get_CardMinecraft" && ins[i + 1].OpCode.Code == Code.Ldc_I4_2)
            {
                ins[i + 1].OpCode = OpCodes.Ldc_I4_0;
                ins[i + 1].Operand = null;
                return;
            }
        }
        throw new Exception("LoadInstanceFinished: CardMinecraft visibility pattern not found");
    }

    // ---------------- Patch 3 ----------------
    // ModModpack.ModpackInstall(File, InstanceName, Logo): the dead "Select Case PackType"
    // dispatch was removed at compile time. Append a replacement and retarget all
    // leave instructions that jumped to the guard throw.

    static void PatchModpackDispatch()
    {
        var t = FindType("PCL.ModModpack");
        var m = FindMethod(t, "ModpackInstall", 3);
        var body = m.Body;
        var ins = body.Instructions;
        var il = body.GetILProcessor();

        // locate `ldstr <guard msg>; newobj Exception::.ctor(string); throw`
        int throwSite = -1;
        for (int i = 0; i + 2 < ins.Count; i++)
        {
            if (ins[i].OpCode.Code != Code.Ldstr) continue;
            if (ins[i + 1].OpCode.Code != Code.Newobj) continue;
            var c = (MethodReference)ins[i + 1].Operand;
            if (c.DeclaringType.FullName != "System.Exception" || c.Parameters.Count != 1) continue;
            if (ins[i + 2].OpCode.Code != Code.Throw) continue;
            throwSite = i;
            break;
        }
        if (throwSite < 0) throw new Exception("ModpackInstall(3): guard throw not found");
        var throwInstr = ins[throwSite];

        int leaveCount = ins.Count(i => (i.OpCode.Code == Code.Leave || i.OpCode.Code == Code.Leave_S) && i.Operand == throwInstr);
        if (leaveCount < 5) throw new Exception("ModpackInstall(3): unexpected leave count " + leaveCount);

        var vResult = body.Variables[0];
        var vArchive = body.Variables[1];
        var vBase = body.Variables[2];
        var vType = body.Variables[4];

        var fCurseForge = FindMethod(t, "InstallPackCurseForge", 5);
        var fModrinth = FindMethod(t, "InstallPackModrinth", 5);
        var fHMCL = FindMethod(t, "InstallPackHMCL", 3);
        var fMMC = FindMethod(t, "InstallPackMMC", 3);
        var fMCBBS = FindMethod(t, "InstallPackMCBBS", 4);
        var fLauncherPack = FindMethod(t, "InstallPackLauncherPack", 3);
        var fCompress = FindMethod(t, "InstallPackCompress", 2);

        // targets
        var case0 = Instruction.Create(OpCodes.Ldarg_0);
        var case1 = Instruction.Create(OpCodes.Ldarg_0);
        var case2 = Instruction.Create(OpCodes.Ldarg_0);
        var case3 = Instruction.Create(OpCodes.Ldarg_0);
        var case4 = Instruction.Create(OpCodes.Ldarg_0);
        var case9 = Instruction.Create(OpCodes.Ldarg_0);
        var caseDefault = Instruction.Create(OpCodes.Ldarg_0);
        var endBlock = Instruction.Create(OpCodes.Ldloc, vResult);
        var retInstr = Instruction.Create(OpCodes.Ret);

        var dispatchStart = Instruction.Create(OpCodes.Ldloc, vType);

        var prog = new List<Instruction>();
        prog.Add(dispatchStart);
        prog.Add(Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)9));
        prog.Add(Instruction.Create(OpCodes.Beq, case9));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vType));
        prog.Add(Instruction.Create(OpCodes.Switch, new[] { case0, case1, case2, case3, case4 }));
        prog.Add(Instruction.Create(OpCodes.Br, caseDefault));

        // case 0: CurseForge(File, Archive, Base, InstanceName, Logo)
        prog.Add(case0);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Ldarg_1));
        prog.Add(Instruction.Create(OpCodes.Ldarg_2));
        prog.Add(Instruction.Create(OpCodes.Call, fCurseForge));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // case 1: HMCL(File, Archive, Base)
        prog.Add(case1);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Call, fHMCL));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // case 2: MMC(File, Archive, Base)
        prog.Add(case2);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Call, fMMC));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // case 3: MCBBS(File, Archive, Base, InstanceName)
        prog.Add(case3);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Ldarg_1));
        prog.Add(Instruction.Create(OpCodes.Call, fMCBBS));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // case 4: Modrinth(File, Archive, Base, InstanceName, Logo)
        prog.Add(case4);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Ldarg_1));
        prog.Add(Instruction.Create(OpCodes.Ldarg_2));
        prog.Add(Instruction.Create(OpCodes.Call, fModrinth));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // case 9: LauncherPack(File, Archive, Base)
        prog.Add(case9);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Ldloc, vBase));
        prog.Add(Instruction.Create(OpCodes.Call, fLauncherPack));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        // default: Compress(File, Archive)
        prog.Add(caseDefault);
        prog.Add(Instruction.Create(OpCodes.Ldloc, vArchive));
        prog.Add(Instruction.Create(OpCodes.Call, fCompress));
        prog.Add(Instruction.Create(OpCodes.Stloc, vResult));
        prog.Add(Instruction.Create(OpCodes.Br, endBlock));

        prog.Add(endBlock);
        prog.Add(retInstr);

        // The outer Using's Finally handler ends at end-of-method; pin it before appending.
        foreach (var h in body.ExceptionHandlers)
        {
            if (h.HandlerType == ExceptionHandlerType.Finally && h.HandlerEnd == null)
                h.HandlerEnd = dispatchStart;
        }

        foreach (var p in prog) il.Append(p);

        // retarget guard jumps
        foreach (var i in ins)
        {
            if ((i.OpCode.Code == Code.Leave || i.OpCode.Code == Code.Leave_S) && i.Operand == throwInstr)
            {
                i.OpCode = OpCodes.Leave;
                i.Operand = dispatchStart;
            }
        }
    }

    // ---------------- Patch 4 ----------------
    // ModModpack.ModpackInstall(): rebuild the dialog + background install entry point.

    static void PatchModpackInstallDialog()
    {
        var t = FindType("PCL.ModModpack");
        var m = FindMethod(t, "ModpackInstall", 0);
        var mWorkerTarget = FindMethod(t, "ModpackInstall", 3);
        var body = m.Body;

        // grab member refs we need before wiping the body
        var selectFile = FindMethodRef("MeloongCore.Wpf.Dialogs", "SelectFile", 4);
        var hint = FindMethodRef("PCL.ModMain", "Hint", 3);
        var runInThread = FindMethodRef("PCL.ModBase", "RunInThread", 1);
        var actionCtor = FindMethodRef("System.Action", ".ctor", 2);

        var listType = selectFile.ReturnType;
        var isNullOrEmpty = MakeMethod("IsNullOrEmpty", mod.TypeSystem.Boolean, mod.TypeSystem.String, false, mod.TypeSystem.String);
        var exType = mod.ImportReference(typeof(System.Exception));
        var getMessage = MakeMethod("get_Message", mod.TypeSystem.String, exType, true);

        // filter: OneOf<..., string> implicit conversion + Nullable<T>.ctor,
        // borrowed from an existing SelectFile call site that passes a filter.
        MethodReference filterImplicit = null, nullableCtor = null;
        ResolveSelectFileFilterRefs(selectFile, ref filterImplicit, ref nullableCtor);

        // reuse an already-instantiated Enumerable.FirstOrDefault<string>(IEnumerable<string>)
        MethodReference firstOrDefault = null;
        foreach (var cand in FindMethodRefs("System.Linq.Enumerable", "FirstOrDefault", 1))
        {
            var gi = cand as GenericInstanceMethod;
            if (gi != null && gi.GenericArguments.Count == 1 && gi.GenericArguments[0].FullName == "System.String")
            {
                firstOrDefault = cand;
                break;
            }
        }
        if (firstOrDefault == null)
        {
            var def = FindMethodRefs("System.Linq.Enumerable", "FirstOrDefault", 1).FirstOrDefault();
            if (def == null) throw new Exception("Enumerable.FirstOrDefault<T> not found");
            var gi = new GenericInstanceMethod(def);
            gi.GenericArguments.Add(mod.TypeSystem.String);
            firstOrDefault = gi;
        }

        var workerField = new FieldDefinition("PclPatchPendingPackFile", FieldAttributes.Private | FieldAttributes.Static, mod.TypeSystem.String);
        t.Fields.Add(workerField);

        var worker = new MethodDefinition("PclPatchModpackInstallWorker",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, mod.TypeSystem.Void);
        t.Methods.Add(worker);
        {
            var wb = worker.Body;
            wb.InitLocals = true;
            var exVar = new VariableDefinition(exType);
            wb.Variables.Add(exVar);
            var wil = wb.GetILProcessor();

            var afterTry = Instruction.Create(OpCodes.Ret);
            var handlerStart = Instruction.Create(OpCodes.Stloc, exVar);

            var tryStart = Instruction.Create(OpCodes.Ldsfld, workerField);
            wil.Append(tryStart);
            wil.Append(Instruction.Create(OpCodes.Ldnull));
            wil.Append(Instruction.Create(OpCodes.Ldnull));
            wil.Append(Instruction.Create(OpCodes.Call, mWorkerTarget));
            wil.Append(Instruction.Create(OpCodes.Pop));
            wil.Append(Instruction.Create(OpCodes.Leave, afterTry));

            wil.Append(handlerStart);
            wil.Append(Instruction.Create(OpCodes.Ldloc, exVar));
            wil.Append(Instruction.Create(OpCodes.Callvirt, getMessage));
            wil.Append(Instruction.Create(OpCodes.Ldc_I4_2)); // HintType.Red
            wil.Append(Instruction.Create(OpCodes.Ldc_I4_1)); // Log := True
            wil.Append(Instruction.Create(OpCodes.Call, hint));
            wil.Append(Instruction.Create(OpCodes.Leave, afterTry));

            wil.Append(afterTry);

            var eh = new ExceptionHandler(ExceptionHandlerType.Catch);
            eh.CatchType = exType;
            eh.TryStart = tryStart;
            eh.TryEnd = handlerStart;
            eh.HandlerStart = handlerStart;
            eh.HandlerEnd = afterTry;
            wb.ExceptionHandlers.Add(eh);
        }

        // rebuild ModpackInstall()
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        body.InitLocals = true;

        var vList = new VariableDefinition(listType);
        var vFile = new VariableDefinition(mod.TypeSystem.String);
        body.Variables.Add(vList);
        body.Variables.Add(vFile);

        var il = body.GetILProcessor();

        var empty = Instruction.Create(OpCodes.Ret);
        var afterLoad = Instruction.Create(OpCodes.Ret);

        il.Append(Instruction.Create(OpCodes.Ldstr, "\u9009\u62e9\u6574\u5408\u5305\u538b\u7f29\u6587\u4ef6"));
        il.Append(Instruction.Create(OpCodes.Ldc_I4_0));
        il.Append(Instruction.Create(OpCodes.Ldnull));
        il.Append(Instruction.Create(OpCodes.Ldstr,
            "\u6574\u5408\u5305\u6587\u4ef6(*.rar;*.zip;*.mrpack)|*.rar;*.zip;*.mrpack"));
        il.Append(Instruction.Create(OpCodes.Call, filterImplicit));
        il.Append(Instruction.Create(OpCodes.Newobj, nullableCtor));
        il.Append(Instruction.Create(OpCodes.Call, selectFile));
        il.Append(Instruction.Create(OpCodes.Stloc, vList));

        il.Append(Instruction.Create(OpCodes.Ldloc, vList));
        il.Append(Instruction.Create(OpCodes.Call, firstOrDefault));
        il.Append(Instruction.Create(OpCodes.Stloc, vFile));

        il.Append(Instruction.Create(OpCodes.Ldloc, vFile));
        il.Append(Instruction.Create(OpCodes.Call, isNullOrEmpty));
        il.Append(Instruction.Create(OpCodes.Brtrue, empty));

        il.Append(Instruction.Create(OpCodes.Ldloc, vFile));
        il.Append(Instruction.Create(OpCodes.Stsfld, workerField));

        il.Append(Instruction.Create(OpCodes.Ldnull));
        il.Append(Instruction.Create(OpCodes.Ldftn, worker));
        il.Append(Instruction.Create(OpCodes.Newobj, actionCtor));
        il.Append(Instruction.Create(OpCodes.Call, runInThread));
        il.Append(Instruction.Create(OpCodes.Br, afterLoad));

        il.Append(empty);
        il.Append(afterLoad);
    }

    // ---------------- Patch 5 ----------------
    // PageDownloadResourceDetail.InitializeStackResourceVersions: restore the
    // "install" click handler for modpack resource versions.

    static void PatchResourceDetailInstall()
    {
        var t = FindType("PCL.PageDownloadResourceDetail");
        var m = FindMethod(t, "InitializeStackResourceVersions", 1);
        var body = m.Body;
        var ins = body.Instructions;
        var il = body.GetILProcessor();

        int callIdx = -1;
        MethodReference toListItem = null;
        for (int i = 0; i < ins.Count; i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (mr != null && mr.Name == "ToListItem" && mr.Parameters.Count == 3)
            {
                callIdx = i;
                toListItem = mr;
                break;
            }
        }
        if (callIdx < 0) throw new Exception("ToListItem call not found");

        int start = callIdx - 5;
        if (start < 0) throw new Exception("ToListItem args not found");
        if (ins[start].OpCode.Code != Code.Ldarg_0) throw new Exception("unexpected arg pattern: " + ins[start]);

        var ctorRef = ((MethodReference)ins[start + 2].Operand);
        var saveLdftn = ins[start + 1];

        var targetField = mod.ImportReference(ins.First(i => i.OpCode.Code == Code.Ldfld &&
            ((FieldReference)i.Operand).Name == "TargetResourceType").Operand as FieldReference);

        var installClick = FindMethod(t, "Install_Click", 2);
        var vBool = body.Variables[1];
        var tail = ins[callIdx + 1];

        var elseLabel = Instruction.Create(OpCodes.Ldarg_0);
        var doneLabel = Instruction.Create(OpCodes.Ldloc, vBool);

        RemoveRange(il, ins, start, callIdx);

        var seq = new List<Instruction>();
        seq.Add(Instruction.Create(OpCodes.Ldarg_0));
        seq.Add(Instruction.Create(OpCodes.Ldfld, targetField));
        seq.Add(Instruction.Create(OpCodes.Ldc_I4_2)); // ResourceTypes.ModPack
        seq.Add(Instruction.Create(OpCodes.Bne_Un, elseLabel));

        // install variant: ToListItem(Install_Click, Save_Click, HasDuplicates)
        seq.Add(Instruction.Create(OpCodes.Ldarg_0));
        seq.Add(Instruction.Create(OpCodes.Ldftn, installClick));
        seq.Add(Instruction.Create(OpCodes.Newobj, ctorRef));
        seq.Add(Instruction.Create(OpCodes.Ldarg_0));
        seq.Add(Instruction.Create(OpCodes.Ldftn, (MethodReference)saveLdftn.Operand));
        seq.Add(Instruction.Create(OpCodes.Newobj, ctorRef));
        seq.Add(Instruction.Create(OpCodes.Br, doneLabel));

        // save-only variant: ToListItem(Save_Click, Nothing, HasDuplicates)
        seq.Add(elseLabel);
        seq.Add(Instruction.Create(OpCodes.Ldftn, (MethodReference)saveLdftn.Operand));
        seq.Add(Instruction.Create(OpCodes.Newobj, ctorRef));
        seq.Add(Instruction.Create(OpCodes.Ldnull));

        seq.Add(doneLabel);
        seq.Add(Instruction.Create(OpCodes.Callvirt, toListItem));

        foreach (var s in seq) il.InsertBefore(tail, s);
    }

    // ---------------- DevKey guard helpers（2.99.1.x）----------------

    // 在方法内定位 `call ModSecret::get_HasDeveloperKey`，返回指令下标；
    // 其后必须紧跟条件转移，否则视为结构已变化（安全回退）。
    static int FindDevKeyGuard(MethodDefinition m, string site)
    {
        var ins = m.Body.Instructions;
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (mr == null || mr.Name != "get_HasDeveloperKey") continue;
            if (mr.DeclaringType.FullName != "PCL.ModSecret") continue;
            var op = ins[i + 1].OpCode.Code;
            if (op != Code.Brtrue && op != Code.Brtrue_S && op != Code.Brfalse && op != Code.Brfalse_S)
                throw new Exception(site + "：HasDeveloperKey 守卫后缺少条件跳转");
            return i;
        }
        throw new Exception(site + "：未找到 ModSecret::get_HasDeveloperKey 守卫");
    }

    // 守卫恒真替换：call（无参、压入 bool）→ ldc.i4.1，栈形状不变。
    static void BypassDevKeyGuard(IList<Instruction> ins, int gi)
    {
        ins[gi].OpCode = OpCodes.Ldc_I4_1;
        ins[gi].Operand = null;
    }

    // 校验守卫后条件跳转的方向：守卫为真时应跳转（brtrue）还是不应跳转（brfalse）。
    // 方向与预期不符即视为结构变化，中止而不写文件。
    static void RequireGuardBranch(IList<Instruction> ins, int gi, bool brtrueExpected, string site)
    {
        var op = ins[gi + 1].OpCode.Code;
        bool isBrtrue = op == Code.Brtrue || op == Code.Brtrue_S;
        if (isBrtrue != brtrueExpected)
            throw new Exception(site + "：守卫跳转方向与预期不符（" + op + "）");
    }

    static int IndexOfInstr(IList<Instruction> ins, Instruction target)
    {
        for (int i = 0; i < ins.Count; i++)
            if (object.ReferenceEquals(ins[i], target)) return i;
        throw new Exception("branch target not found");
    }

    // 自 from 起最多 window 条指令内查找名为 name 的成员引用（方法或字段），
    // 用于确认守卫分支确实通向官方完整实现。
    static bool HasMemberRef(IList<Instruction> ins, Instruction from, int window, string name)
    {
        int start = IndexOfInstr(ins, from);
        for (int i = start; i < Math.Min(ins.Count, start + window); i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (mr != null && mr.Name == name) return true;
            var fr = ins[i].Operand as FieldReference;
            if (fr != null && fr.Name == name) return true;
        }
        return false;
    }

    static bool HasOpCode(IList<Instruction> ins, Instruction from, int window, Code code)
    {
        int start = IndexOfInstr(ins, from);
        for (int i = start; i < Math.Min(ins.Count, start + window); i++)
            if (ins[i].OpCode.Code == code) return true;
        return false;
    }

    // Patch 1（2.99.1.x）：LoaderInit 的 brtrue 指向真实 DlClientListLoader 分支。
    static void PatchDevKeyGuardLoaderInit()
    {
        var m = FindMethod(FindType("PCL.PageDownloadInstall"), "LoaderInit", 0);
        var ins = m.Body.Instructions;
        int gi = FindDevKeyGuard(m, "LoaderInit");
        RequireGuardBranch(ins, gi, true, "LoaderInit");
        if (!HasMemberRef(ins, (Instruction)ins[gi + 1].Operand, 16, "DlClientListLoader"))
            throw new Exception("LoaderInit：完整分支中未找到 DlClientListLoader");
        BypassDevKeyGuard(ins, gi);
    }

    // Patch 2（2.99.1.x）：CardMinecraft.Visibility = If(HasDeveloperKey, Visible, Collapsed)。
    // IL 形如 `call 守卫 / brfalse→折叠 / ldc.i4.0 / br.s→setVis / ldc.i4.2 / set_Visibility`，
    // 守卫恒真后落入 ldc.i4.0（Visible）分支。
    static void PatchDevKeyGuardModifyVisibility()
    {
        var m = FindMethod(FindType("PCL.PageDownloadModify"), "LoadInstanceFinished", 1);
        var ins = m.Body.Instructions;
        int gi = FindDevKeyGuard(m, "LoadInstanceFinished");
        var prev = ins[gi - 1].Operand as MethodReference;
        if (prev == null || prev.Name != "get_CardMinecraft")
            throw new Exception("LoadInstanceFinished：守卫前不是 get_CardMinecraft");
        RequireGuardBranch(ins, gi, false, "LoadInstanceFinished");
        if (ins[gi + 2].OpCode.Code != Code.Ldc_I4_0)
            throw new Exception("LoadInstanceFinished：守卫真值分支不是 Visible");
        if (ins[gi + 4].OpCode.Code != Code.Ldc_I4_2 ||
            !object.ReferenceEquals(ins[gi + 1].Operand, ins[gi + 4]))
            throw new Exception("LoadInstanceFinished：守卫假值分支不是 Collapsed");
        var setVis = ins[gi + 5].Operand as MethodReference;
        if (setVis == null || setVis.Name != "set_Visibility")
            throw new Exception("LoadInstanceFinished：未找到 set_Visibility");
        BypassDevKeyGuard(ins, gi);
    }

    // Patch 3（2.99.1.x）：brtrue 越过 throw 进入官方 Select Case 分发（switch）。
    static void PatchDevKeyGuardModpackDispatch()
    {
        var m = FindMethod(FindType("PCL.ModModpack"), "ModpackInstall", 3);
        var ins = m.Body.Instructions;
        int gi = FindDevKeyGuard(m, "ModpackInstall(3)");
        RequireGuardBranch(ins, gi, true, "ModpackInstall(3)");
        var ctor = ins[gi + 3].Operand as MethodReference;
        if (ins[gi + 2].OpCode.Code != Code.Ldstr ||
            ctor == null || ctor.DeclaringType.FullName != "System.Exception" || ctor.Parameters.Count != 1 ||
            ins[gi + 4].OpCode.Code != Code.Throw)
            throw new Exception("ModpackInstall(3)：守卫回落处不是 throw 限制异常");
        if (!HasOpCode(ins, (Instruction)ins[gi + 1].Operand, 4, Code.Switch))
            throw new Exception("ModpackInstall(3)：完整分支中未找到 switch 分发");
        if (!HasMemberRef(ins, (Instruction)ins[gi + 1].Operand, 32, "InstallPackCurseForge"))
            throw new Exception("ModpackInstall(3)：完整分支中未找到 InstallPack 调用");
        BypassDevKeyGuard(ins, gi);
    }

    // Patch 4（2.99.1.x）：brtrue 越过 Hint 提示进入官方整合包选择对话框（SelectFile）。
    static void PatchDevKeyGuardModpackDialog()
    {
        var m = FindMethod(FindType("PCL.ModModpack"), "ModpackInstall", 0);
        var ins = m.Body.Instructions;
        int gi = FindDevKeyGuard(m, "ModpackInstall()");
        RequireGuardBranch(ins, gi, true, "ModpackInstall()");
        var hint = ins[gi + 5].Operand as MethodReference;
        if (ins[gi + 2].OpCode.Code != Code.Ldstr ||
            ins[gi + 3].OpCode.Code != Code.Ldc_I4_2 ||
            ins[gi + 4].OpCode.Code != Code.Ldc_I4_1 ||
            hint == null || hint.Name != "Hint" || hint.Parameters.Count != 3 ||
            hint.DeclaringType.FullName != "PCL.ModMain" ||
            ins[gi + 6].OpCode.Code != Code.Ret)
            throw new Exception("ModpackInstall()：守卫回落处不是 Hint 提示");
        if (!HasMemberRef(ins, (Instruction)ins[gi + 1].Operand, 64, "SelectFile"))
            throw new Exception("ModpackInstall()：完整分支中未找到 SelectFile 对话框");
        BypassDevKeyGuard(ins, gi);
    }

    // Patch 5（2.99.1.x）：守卫恒真后落入 TargetResourceType 检查，
    // 整合包资源恢复 Install_Click 一级按钮，其余资源仍走仅保存变体。
    static void PatchDevKeyGuardResourceVersions()
    {
        var m = FindMethod(FindType("PCL.PageDownloadResourceDetail"), "InitializeStackResourceVersions", 1);
        var ins = m.Body.Instructions;
        int gi = FindDevKeyGuard(m, "InitializeStackResourceVersions");
        RequireGuardBranch(ins, gi, false, "InitializeStackResourceVersions");
        var fld = ins[gi + 3].Operand as FieldReference;
        if (fld == null || fld.Name != "TargetResourceType")
            throw new Exception("InitializeStackResourceVersions：守卫真值分支未检查 TargetResourceType");
        if (ins[gi + 4].OpCode.Code != Code.Ldc_I4_2)
            throw new Exception("InitializeStackResourceVersions：TargetResourceType 比较值不是 ModPack");
        var bne = ins[gi + 5].OpCode.Code;
        if (bne != Code.Bne_Un && bne != Code.Bne_Un_S)
            throw new Exception("InitializeStackResourceVersions：缺少 TargetResourceType 条件跳转");
        if (!HasMemberRef(ins, ins[gi + 2], 32, "ToListItem"))
            throw new Exception("InitializeStackResourceVersions：完整分支中未找到 ToListItem");
        BypassDevKeyGuard(ins, gi);
    }
}
