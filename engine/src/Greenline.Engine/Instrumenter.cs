using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Greenline.Engine;

/// <summary>
/// Rewrites assemblies with Mono.Cecil:
///  - before every sequence point (≈ every statement)  : ldc.i4 id ; call Tracker.Hit(int)
///  - at the start of every test method                 : ldstr "Ns.Class.Method" ; call Tracker.EnterTest(string)
/// The point id maps to (source file, line) in <see cref="CoverageStore"/>.
/// </summary>
public sealed class Instrumenter
{
    public const string RuntimeAssemblyName = "Greenline.Runtime";
    private const string TrackerNamespace = "Greenline.Runtime";
    private const string TrackerName = "Tracker";
    private const string MarkerTypeName = "<GreenlineInstrumented>";

    private static readonly HashSet<string> TestAttributeNames = new(StringComparer.Ordinal)
    {
        // xUnit
        "FactAttribute", "TheoryAttribute", "SkippableFactAttribute", "SkippableTheoryAttribute",
        // NUnit
        "TestAttribute", "TestCaseAttribute", "TestCaseSourceAttribute",
        // MSTest
        "TestMethodAttribute", "DataTestMethodAttribute",
    };

    private readonly CoverageStore _store;
    private readonly Dictionary<string, bool> _attributeCache = new(StringComparer.Ordinal);

    private readonly string _sourceRoot;

    /// <param name="sourceRoot">Shadow copy of the workspace: only code from files under it is tracked.</param>
    public Instrumenter(CoverageStore store, string sourceRoot)
    {
        _store = store;
        _sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot)) + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// The user's own source files: under the workspace and not generated into bin/obj.
    /// Excludes e.g. the Main method that Microsoft.NET.Test.Sdk compiles from the NuGet cache.
    /// </summary>
    private bool IsUserSource(string path)
    {
        if (!path.StartsWith(_sourceRoot, Paths.Comparison)) return false;
        var segments = path[_sourceRoot.Length..].Split('/', '\\');
        return !segments.Any(s => s.Equals("obj", StringComparison.OrdinalIgnoreCase) || s.Equals("bin", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Instruments every workspace assembly in the test project's output folder.
    /// Returns the tests discovered in the test assembly itself.
    /// </summary>
    public List<TestInfo> ProcessOutputDirectory(ProjectInfo project, ISet<string> workspaceAssemblies, HashSet<int> activePoints)
    {
        var tests = new List<TestInfo>();
        var targetPath = Path.GetFullPath(project.TargetPath!);
        var directory = Path.GetDirectoryName(targetPath)!;
        foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
        {
            var name = Path.GetFileNameWithoutExtension(dll);
            if (!workspaceAssemblies.Contains(name) || name.Equals(RuntimeAssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isTestAssembly = Paths.Comparer.Equals(Path.GetFullPath(dll), targetPath);
            var found = ProcessAssembly(dll, isTestAssembly ? project.Name : null, activePoints);
            if (isTestAssembly) tests.AddRange(found);
        }

        return tests;
    }

    private List<TestInfo> ProcessAssembly(string path, string? projectName, HashSet<int> activePoints)
    {
        var tests = new List<TestInfo>();
        var pdbPath = Path.ChangeExtension(path, ".pdb");
        var externalPdb = File.Exists(pdbPath);

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(path)!);

        ModuleDefinition module;
        try
        {
            module = ModuleDefinition.ReadModule(path, new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadSymbols = true,
                InMemory = true,
                ReadingMode = ReadingMode.Immediate,
            });
        }
        catch (Exception ex)
        {
            Log.Write($"Skipping {Path.GetFileName(path)} (no usable symbols?): {ex.Message}");
            return tests;
        }

        using (module)
        {
            var testMethods = projectName != null ? FindTests(module) : new List<(MethodDefinition Method, string Id)>();
            foreach (var (method, id) in testMethods)
            {
                var sp = FirstSequencePoint(method);
                tests.Add(new TestInfo
                {
                    Id = id,
                    Project = projectName!,
                    ClassName = method.DeclaringType.FullName.Replace('/', '+'),
                    MethodName = method.Name,
                    File = sp?.Document?.Url is { } url ? Paths.Normalize(url) : null,
                    Line = sp?.StartLine,
                    Discovered = true,
                    HasRenamedCases = MayRenameCases(method),
                });
            }

            if (module.Types.Any(t => t.Namespace.Length == 0 && t.Name == MarkerTypeName))
            {
                // Already instrumented by a previous cycle (MSBuild did not overwrite it).
                ScanExistingProbes(module, activePoints);
                Log.Write($"{Path.GetFileName(path)} already instrumented");
                return tests;
            }

            try
            {
                var runtime = module.AssemblyReferences.FirstOrDefault(r => r.Name == RuntimeAssemblyName);
                if (runtime == null)
                {
                    runtime = new AssemblyNameReference(RuntimeAssemblyName, new Version(1, 0, 0, 0));
                    module.AssemblyReferences.Add(runtime);
                }

                var tracker = new TypeReference(TrackerNamespace, TrackerName, module, runtime);
                var hit = new MethodReference("Hit", module.TypeSystem.Void, tracker) { HasThis = false };
                hit.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                var enterTest = new MethodReference("EnterTest", module.TypeSystem.Void, tracker) { HasThis = false };
                enterTest.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

                var testIds = new Dictionary<MethodDefinition, string>();
                foreach (var (method, id) in testMethods) testIds[method] = id;

                foreach (var type in module.GetTypes().ToList())
                {
                    foreach (var method in type.Methods)
                    {
                        if (!method.HasBody || method.Body.Instructions.Count == 0) continue;
                        AddProbes(method, hit, activePoints);
                        if (testIds.TryGetValue(method, out var testId)) AddEnterTest(method, enterTest, testId);
                    }
                }

                module.Types.Add(new TypeDefinition(string.Empty, MarkerTypeName,
                    TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object));
                module.Attributes &= ~ModuleAttributes.StrongNameSigned;

                // Write to a temporary folder by FILE NAME: Cecil then picks the right symbol writer
                // (portable or embedded PDB). Writing symbols to a Stream is not supported by its default provider.
                var tempDirectory = Path.Combine(Path.GetTempPath(), "greenline-cecil", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirectory);
                try
                {
                    var tempDll = Path.Combine(tempDirectory, Path.GetFileName(path));
                    var tempPdb = Path.ChangeExtension(tempDll, ".pdb");
                    module.Write(tempDll, new WriterParameters { WriteSymbols = true });

                    // Delete then copy: never write through a hard link into another project's output.
                    File.Delete(path);
                    File.Copy(tempDll, path);
                    if (File.Exists(tempPdb))
                    {
                        if (File.Exists(pdbPath)) File.Delete(pdbPath);
                        File.Copy(tempPdb, pdbPath);
                    }
                    else if (externalPdb)
                    {
                        Log.Write($"WARNING: no PDB written for {Path.GetFileName(path)}");
                    }
                }
                finally
                {
                    try { Directory.Delete(tempDirectory, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
                }

                Log.Write($"Instrumented {Path.GetFileName(path)}" + (testMethods.Count > 0 ? $" ({testMethods.Count} test(s))" : string.Empty));
            }
            catch (Exception ex)
            {
                Log.Write($"Instrumentation failed for {Path.GetFileName(path)}: {ex}");
            }
        }

        return tests;
    }

    private void AddProbes(MethodDefinition method, MethodReference hit, HashSet<int> activePoints)
    {
        var debug = method.DebugInformation;
        if (debug == null || !debug.HasSequencePoints) return;

        var body = method.Body;
        var byOffset = new Dictionary<int, Instruction>();
        foreach (var instruction in body.Instructions) byOffset[instruction.Offset] = instruction;

        var probes = new List<(Instruction Target, int Id)>();
        var seen = new HashSet<Instruction>();
        foreach (var sp in debug.SequencePoints)
        {
            if (sp.IsHidden || sp.Document?.Url is null) continue;
            var file = Paths.Normalize(sp.Document.Url);
            if (!IsUserSource(file)) continue;
            if (!byOffset.TryGetValue(sp.Offset, out var target) || !seen.Add(target)) continue;

            var id = _store.GetPointId(file, sp.StartLine);
            activePoints.Add(id);
            probes.Add((target, id));
        }

        if (probes.Count == 0) return;

        body.SimplifyMacros();
        var il = body.GetILProcessor();
        foreach (var (target, id) in probes)
        {
            var load = il.Create(OpCodes.Ldc_I4, id);
            var call = il.Create(OpCodes.Call, hit);
            il.InsertBefore(target, load);
            il.InsertBefore(target, call);
            Redirect(body, target, load);
        }
        body.OptimizeMacros();
    }

    private static void AddEnterTest(MethodDefinition method, MethodReference enterTest, string testId)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var first = body.Instructions[0];
        var load = il.Create(OpCodes.Ldstr, testId);
        il.InsertBefore(first, load);
        il.InsertBefore(first, il.Create(OpCodes.Call, enterTest));
        Redirect(body, first, load);
        body.OptimizeMacros();
    }

    /// <summary>Anything that jumped to <paramref name="oldTarget"/> must now jump to the probe in front of it.</summary>
    private static void Redirect(MethodBody body, Instruction oldTarget, Instruction newTarget)
    {
        foreach (var instruction in body.Instructions)
        {
            if (ReferenceEquals(instruction.Operand, oldTarget))
            {
                instruction.Operand = newTarget;
            }
            else if (instruction.Operand is Instruction[] targets)
            {
                for (var i = 0; i < targets.Length; i++)
                {
                    if (ReferenceEquals(targets[i], oldTarget)) targets[i] = newTarget;
                }
            }
        }

        foreach (var handler in body.ExceptionHandlers)
        {
            if (ReferenceEquals(handler.TryStart, oldTarget)) handler.TryStart = newTarget;
            if (ReferenceEquals(handler.TryEnd, oldTarget)) handler.TryEnd = newTarget;
            if (ReferenceEquals(handler.HandlerStart, oldTarget)) handler.HandlerStart = newTarget;
            if (ReferenceEquals(handler.HandlerEnd, oldTarget)) handler.HandlerEnd = newTarget;
            if (ReferenceEquals(handler.FilterStart, oldTarget)) handler.FilterStart = newTarget;
        }
    }

    private static void ScanExistingProbes(ModuleDefinition module, HashSet<int> activePoints)
    {
        foreach (var type in module.GetTypes())
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                var instructions = method.Body.Instructions;
                for (var i = 1; i < instructions.Count; i++)
                {
                    if (instructions[i].OpCode.Code == Code.Call
                        && instructions[i].Operand is MethodReference { Name: "Hit" } target
                        && target.DeclaringType.Namespace == TrackerNamespace
                        && target.DeclaringType.Name == TrackerName
                        && TryGetInt(instructions[i - 1], out var id))
                    {
                        activePoints.Add(id);
                    }
                }
            }
        }
    }

    private static bool TryGetInt(Instruction instruction, out int value)
    {
        switch (instruction.OpCode.Code)
        {
            case Code.Ldc_I4: value = (int)instruction.Operand; return true;
            case Code.Ldc_I4_S: value = (sbyte)instruction.Operand; return true;
            case Code.Ldc_I4_M1: value = -1; return true;
            case Code.Ldc_I4_0: value = 0; return true;
            case Code.Ldc_I4_1: value = 1; return true;
            case Code.Ldc_I4_2: value = 2; return true;
            case Code.Ldc_I4_3: value = 3; return true;
            case Code.Ldc_I4_4: value = 4; return true;
            case Code.Ldc_I4_5: value = 5; return true;
            case Code.Ldc_I4_6: value = 6; return true;
            case Code.Ldc_I4_7: value = 7; return true;
            case Code.Ldc_I4_8: value = 8; return true;
            default: value = 0; return false;
        }
    }

    private List<(MethodDefinition Method, string Id)> FindTests(ModuleDefinition module)
    {
        var tests = new List<(MethodDefinition, string)>();
        foreach (var type in module.GetTypes())
        {
            // Tests declared in abstract base classes run under the derived class name.
            if (type.IsAbstract && !type.IsSealed) continue;
            foreach (var method in type.Methods)
            {
                if (!method.HasCustomAttributes) continue;
                if (method.CustomAttributes.Any(a => IsTestAttribute(a.AttributeType)))
                {
                    tests.Add((method, type.FullName.Replace('/', '+') + "." + method.Name));
                }
            }
        }
        return tests;
    }

    /// <summary>NUnit: [TestCase(TestName = "…")], or a [TestCaseSource] whose cases can call SetName.</summary>
    private static bool MayRenameCases(MethodDefinition method) => method.CustomAttributes.Any(a =>
        a.AttributeType.Name == "TestCaseSourceAttribute"
        || (a.AttributeType.Name == "TestCaseAttribute" && a.Properties.Any(p => p.Name == "TestName")));

    private bool IsTestAttribute(TypeReference attributeType)
    {
        if (_attributeCache.TryGetValue(attributeType.FullName, out var cached)) return cached;

        var result = false;
        var current = attributeType;
        for (var depth = 0; current != null && depth < 6; depth++)
        {
            if (TestAttributeNames.Contains(current.Name)) { result = true; break; }

            var scope = current.Scope?.Name ?? string.Empty;
            if (scope.StartsWith("System", StringComparison.Ordinal) || scope is "mscorlib" or "netstandard") break;

            TypeDefinition? definition;
            try { definition = current.Resolve(); }
            catch { break; }
            current = definition?.BaseType;
        }

        _attributeCache[attributeType.FullName] = result;
        return result;
    }

    private static SequencePoint? FirstSequencePoint(MethodDefinition method)
    {
        var direct = method.DebugInformation?.SequencePoints.FirstOrDefault(s => !s.IsHidden);
        if (direct != null) return direct;

        // async / iterator: the code lives in the state machine's MoveNext.
        foreach (var attribute in method.CustomAttributes)
        {
            if (attribute.AttributeType.Name is not ("AsyncStateMachineAttribute" or "IteratorStateMachineAttribute" or "AsyncIteratorStateMachineAttribute"))
            {
                continue;
            }
            if (attribute.ConstructorArguments.Count != 1 || attribute.ConstructorArguments[0].Value is not TypeReference stateMachine)
            {
                continue;
            }

            TypeDefinition? definition;
            try { definition = stateMachine as TypeDefinition ?? stateMachine.Resolve(); }
            catch { continue; }

            var moveNext = definition?.Methods.FirstOrDefault(m => m.Name == "MoveNext");
            var inner = moveNext?.DebugInformation?.SequencePoints.FirstOrDefault(s => !s.IsHidden);
            if (inner != null) return inner;
        }

        return null;
    }
}
