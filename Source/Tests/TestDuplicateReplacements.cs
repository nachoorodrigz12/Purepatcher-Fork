using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil.Cil;
using PurePatcher;
using PurePatcher.Annotations;
using PurePatcher.Process;
using TestAssemblyTarget;

namespace Tests;

// Second consumer of ReplaceMethodTarget.InstanceMethod, living in this test
// assembly so the duplicate path can be exercised: TestAssembly's replacement
// is applied first, this one second (last wins), with an always-on warning.
public static class DuplicateReplacementProbe {
    [ReplaceMethod(typeof(ReplaceMethodTarget), nameof(ReplaceMethodTarget.InstanceMethod))]
    public static int ReplaceInstanceMethodDuplicate(ReplaceMethodTarget self, int value) {
        return 4242;
    }
}

internal class TestDuplicateReplacements : Test {
    private readonly List<string> _warnings = [];

    [OneTimeSetUp]
    public override void Setup() {
        base.Setup();

        Logger.WarningFunc = msg => _warnings.Add(msg);

        var testsAsm = Set.AddAssembly(
            "Tests.dll", Path.Combine(AppContext.BaseDirectory, "Tests.dll"), null);
        testsAsm.ProcessAttributes = true;

        MethodReplacer.RunReplacements(Set);
    }

    [OneTimeTearDown]
    public void Teardown() {
        Logger.WarningFunc = null;
    }

    [Test]
    public void TestDuplicateReplacementLastWinsAndWarns() {
        Assert.That(_warnings, Has.Count.EqualTo(1));
        Assert.That(_warnings[0], Does.Contain("Duplicate [ReplaceMethod]"));
        Assert.That(_warnings[0], Does.Contain(nameof(ReplaceMethodTarget.InstanceMethod)));
        Assert.That(_warnings[0], Does.Contain(nameof(DuplicateReplacementProbe)));
        Assert.That(_warnings[0], Does.Contain("MethodReplacement"));

        var type = TargetAsm.ModuleDefinition.GetType(
            $"{nameof(TestAssemblyTarget)}.{nameof(ReplaceMethodTarget)}");
        var method = type.Methods.Single(method => method.Name == nameof(ReplaceMethodTarget.InstanceMethod));
        var constant = method.Body.Instructions
            .Single(instruction => instruction.OpCode == OpCodes.Ldc_I4)
            .Operand;

        Assert.That(constant, Is.EqualTo(4242));
    }
}
