using Mono.Cecil;
using Mono.Cecil.Cil;
using Ro3Emu.ClientPatching;

namespace Ro3Emu.Setup.Tests;

/// <summary>
/// The text sinks on synthetic client assemblies: TMP, HUDTextHelper, LauncherLanguage, LanguageMain and the MeshUI
/// HUDUber.Text path, plus repeated patching (no hook may be inserted twice).
/// </summary>
public sealed class TextSinkTests : IDisposable
{
    const string LocType = "Ro3Emu.Loc.Ro3Loc";
    readonly string _dir = Directory.CreateTempSubdirectory("ro3emu-textsink-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static AssemblyDefinition NewAssembly(string name)
    {
        var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0)), name, ModuleKind.Dll);
        return assembly;
    }

    static TypeDefinition Type(ModuleDefinition module, string ns, string name, TypeAttributes attributes = TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed)
    {
        var type = new TypeDefinition(ns, name, attributes, module.TypeSystem.Object);
        module.Types.Add(type);
        return type;
    }

    static MethodDefinition Method(ModuleDefinition module, TypeDefinition type, string name, bool instance,
        TypeReference returns, params (TypeReference Type, string Name)[] parameters)
    {
        var attributes = (instance ? MethodAttributes.Public : MethodAttributes.Public | MethodAttributes.Static) | MethodAttributes.HideBySig;
        var method = new MethodDefinition(name, attributes, returns);
        foreach (var (parameterType, parameterName) in parameters)
            method.Parameters.Add(new ParameterDefinition(parameterName, ParameterAttributes.None, parameterType));
        type.Methods.Add(method);
        return method;
    }

    static void ReturnArgument(MethodDefinition method, int parameter = 0)
    {
        var il = method.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ldarg, method.Parameters[parameter]));
        il.Append(il.Create(OpCodes.Ret));
    }

    /// <summary>A Ro3Emu.Loc.dll carrying only the Ro3Loc methods the sinks import.</summary>
    string LocDll()
    {
        using var assembly = NewAssembly("Ro3Emu.Loc");
        var module = assembly.MainModule;
        var type = Type(module, "Ro3Emu.Loc", "Ro3Loc");
        foreach (var name in new[] { "Map", "MapAwake", "MapHud" })
            ReturnArgument(Method(module, type, name, false, module.TypeSystem.String, (module.TypeSystem.String, "text")));
        var sid = Method(module, type, "Sid", false, module.TypeSystem.String,
            (module.TypeSystem.String, "value"), (module.TypeSystem.Int64, "sid"));
        ReturnArgument(sid);
        var path = Path.Combine(_dir, "Ro3Emu.Loc.dll");
        assembly.Write(path);
        return path;
    }

    /// <summary>A Ro3Emu.ClientHooks.dll with the TextFit.Touch hook TMP applies.</summary>
    static string HooksDll(string directory)
    {
        using var assembly = NewAssembly("Ro3Emu.ClientHooks");
        var module = assembly.MainModule;
        var type = Type(module, "Ro3Emu.ClientHooks", "TextFit");
        var touch = Method(module, type, "Touch", false, module.TypeSystem.Void, (module.TypeSystem.Object, "label"));
        touch.Body.GetILProcessor().Emit(OpCodes.Ret);
        var path = Path.Combine(directory, "Ro3Emu.ClientHooks.dll");
        assembly.Write(path);
        return path;
    }

    static bool Calls(MethodDefinition method, string type, string name) =>
        method.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference call
            && call.DeclaringType.FullName == type && call.Name == name);

    [Fact]
    public void TmpSettersAndAwakeAreMappedOnceAndRepatchingAddsNothing()
    {
        using var assembly = NewAssembly("Unity.TextMeshPro");
        var module = assembly.MainModule;
        var tmpText = Type(module, "TMPro", "TMP_Text", TypeAttributes.Public | TypeAttributes.Class);
        var text = new FieldDefinition("m_text", FieldAttributes.Private, module.TypeSystem.String);
        tmpText.Fields.Add(text);
        var setText = Method(module, tmpText, "set_text", true, module.TypeSystem.Void, (module.TypeSystem.String, "value"));
        setText.Body.GetILProcessor().Emit(OpCodes.Ret);
        var setText2 = Method(module, tmpText, "SetText", true, module.TypeSystem.Void, (module.TypeSystem.String, "value"));
        setText2.Body.GetILProcessor().Emit(OpCodes.Ret);
        foreach (var typeName in new[] { "TextMeshProUGUI", "TextMeshPro" })
        {
            var type = Type(module, "TMPro", typeName, TypeAttributes.Public | TypeAttributes.Class);
            var awake = Method(module, type, "Awake", true, module.TypeSystem.Void);
            awake.Body.GetILProcessor().Emit(OpCodes.Ret);
        }
        var loc = LocDll();
        var hooks = HooksDll(_dir);

        Assert.Contains("TMP_Text 2 setters", TextSink.PatchTmp(module, loc, hooks));
        Assert.True(Calls(setText, LocType, "Map"));
        Assert.True(Calls(setText2, LocType, "Map"));
        Assert.True(Calls(setText, "Ro3Emu.ClientHooks.TextFit", "Touch"));
        foreach (var typeName in new[] { "TextMeshProUGUI", "TextMeshPro" })
        {
            var awake = module.Types.Single(t => t.Namespace == "TMPro" && t.Name == typeName).Methods.Single(m => m.Name == "Awake");
            Assert.True(Calls(awake, LocType, "MapAwake"));
        }

        int before = module.Types.Sum(t => t.Methods.Where(m => m.HasBody).Sum(m => m.Body.Instructions.Count));
        TextSink.PatchTmp(module, loc, hooks);
        int after = module.Types.Sum(t => t.Methods.Where(m => m.HasBody).Sum(m => m.Body.Instructions.Count));
        Assert.Equal(before, after);
    }

    [Fact]
    public void HudAndLauncherAndLanguageMainAreMappedOnceAndRepatchingAddsNothing()
    {
        var loc = LocDll();
        using var hud = NewAssembly("HUD");
        var hudModule = hud.MainModule;
        var helper = Type(hudModule, "", "HUDTextHelper", TypeAttributes.Public | TypeAttributes.Class);
        var wordCell = Method(hudModule, helper, "SetWordCell", true, hudModule.TypeSystem.Void, (hudModule.TypeSystem.String, "kName"));
        wordCell.Body.GetILProcessor().Emit(OpCodes.Ret);
        Assert.Contains("SetWordCell x1", TextSink.PatchHud(hudModule, loc));
        Assert.True(Calls(wordCell, LocType, "MapHud"));
        int hudBefore = wordCell.Body.Instructions.Count;
        TextSink.PatchHud(hudModule, loc);
        Assert.Equal(hudBefore, wordCell.Body.Instructions.Count);

        using var launcher = NewAssembly("HappyEngine.Resource");
        var launcherModule = launcher.MainModule;
        var language = Type(launcherModule, "HappyEngine.Runtime.NewRuntimeSystem", "LauncherLanguage");
        var get = Method(launcherModule, language, "Get", false, launcherModule.TypeSystem.String, (launcherModule.TypeSystem.String, "key"));
        ReturnArgument(get);
        Assert.Contains("LauncherLanguage.Get", TextSink.PatchLauncher(launcherModule, loc));
        Assert.True(Calls(get, LocType, "Map"));
        int getBefore = get.Body.Instructions.Count;
        TextSink.PatchLauncher(launcherModule, loc);
        Assert.Equal(getBefore, get.Body.Instructions.Count);

        using var game = NewAssembly("Assembly-CSharp");
        var gameModule = game.MainModule;
        var main = Type(gameModule, "", "LanguageMain");
        var sid = Method(gameModule, main, "Obf_gO", false, gameModule.TypeSystem.String, (gameModule.TypeSystem.Int64, "sid"));
        var il = sid.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, "value");
        il.Emit(OpCodes.Ret);
        Assert.Contains("LanguageMain.Get(sid)", TextSink.PatchLanguageGet(gameModule, loc));
        Assert.True(Calls(sid, LocType, "Sid"));
        int sidBefore = sid.Body.Instructions.Count;
        TextSink.PatchLanguageGet(gameModule, loc);
        Assert.Equal(sidBefore, sid.Body.Instructions.Count);
    }

    [Fact]
    public void MeshUiSetTextAndRebuildCharInfoAreMappedOnceAndRepatchingAddsNothing()
    {
        using var game = NewAssembly("Assembly-CSharp");
        var module = game.MainModule;
        var textType = Type(module, "HUDUber", "Text", TypeAttributes.Public | TypeAttributes.Class);
        var field = new FieldDefinition("m_kStrText", FieldAttributes.Private, module.TypeSystem.String);
        textType.Fields.Add(field);
        var setText = Method(module, textType, "SetText", true, module.TypeSystem.Void, (module.TypeSystem.String, "value"));
        var body = setText.Body.GetILProcessor();
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Ldarg_1);
        body.Emit(OpCodes.Stfld, field);
        body.Emit(OpCodes.Ret);
        var rebuild = Method(module, textType, "RebuildCharInfo", true, module.TypeSystem.Void);
        rebuild.Body.GetILProcessor().Emit(OpCodes.Ret);
        var loc = LocDll();

        Assert.Contains("HUDUber.Text", TextSink.PatchMeshUi(module, loc));
        Assert.True(Calls(setText, LocType, "MapHud"));
        Assert.True(Calls(rebuild, LocType, "MapHud"));
        Assert.True(setText.Body.Instructions[0].OpCode == OpCodes.Ldarg_1 || setText.Body.Instructions[0].OpCode == OpCodes.Ldarg);
        Assert.Equal(OpCodes.Call, setText.Body.Instructions[1].OpCode);
        Assert.Equal(OpCodes.Starg, setText.Body.Instructions[2].OpCode);
        Assert.Equal(OpCodes.Ldfld, rebuild.Body.Instructions[2].OpCode);
        Assert.Equal(OpCodes.Call, rebuild.Body.Instructions[3].OpCode);
        Assert.Equal(OpCodes.Stfld, rebuild.Body.Instructions[4].OpCode);

        int setTextBefore = setText.Body.Instructions.Count;
        int rebuildBefore = rebuild.Body.Instructions.Count;
        TextSink.PatchMeshUi(module, loc);
        Assert.Equal(setTextBefore, setText.Body.Instructions.Count);
        Assert.Equal(rebuildBefore, rebuild.Body.Instructions.Count);
    }

    [Fact]
    public void MeshUiPatchRefusesAnUnknownClientBuild()
    {
        using var game = NewAssembly("Assembly-CSharp");
        var loc = LocDll();
        var error = Assert.Throws<InvalidOperationException>(() => TextSink.PatchMeshUi(game.MainModule, loc));
        Assert.Contains("HUDUber.Text not found", error.Message);
    }
}
