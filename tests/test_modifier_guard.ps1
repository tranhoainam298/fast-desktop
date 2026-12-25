# Pure modifier guard regression test. No P/Invoke or actual user input is executed.
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$production = [IO.File]::ReadAllText((Join-Path $projectRoot 'NativeMethods.cs'))
$start = $production.IndexOf('private static readonly int[] ModifierKeys', [StringComparison]::Ordinal)
$end = if ($start -ge 0) { $production.IndexOf('public static bool AnyKeyboardModifierPressed()', $start, [StringComparison]::Ordinal) } else { -1 }
if ($start -lt 0 -or $end -lt $start) { throw 'Could not locate the exact pure production modifier predicate.' }
$fragment = $production.Substring($start, $end - $start)
# Compile only the real production array and delegate-based predicate into an isolated type.
# The fake key-state function cannot call Windows or affect the desktop.
$typeName = 'FastDesktopModifierGuardProbe_' + [Guid]::NewGuid().ToString('N')
$source = @"
using System;
public static class $typeName {
$fragment
public static int Run() {
    int passed = 0;
    void Check(bool condition, string name) {
        if (!condition) throw new Exception("FAIL " + name);
        Console.WriteLine("PASS " + name);
        passed++;
    }
    int[] expected = { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 };
    Check(!AnyKeyboardModifierPressed(vk => (short)0), "none physically held");
    foreach (int modifier in expected) {
        Check(AnyKeyboardModifierPressed(vk => vk == modifier ? unchecked((short)0x8000) : (short)0), "held modifier VK " + modifier.ToString("X2"));
        Check(!AnyKeyboardModifierPressed(vk => vk == modifier ? (short)1 : (short)0), "low bit alone ignored VK " + modifier.ToString("X2"));
    }
    Check(!AnyKeyboardModifierPressed(vk => vk == 0x41 ? unchecked((short)0x8000) : (short)0), "ordinary key not considered modifier");
    Check(AnyKeyboardModifierPressed(vk => vk == 0x41 || vk == 0xA4 ? unchecked((short)0x8000) : (short)0), "ordinary key and unrequested Alt modifier");
    return passed;
}
}
"@
$probe = @(Add-Type -TypeDefinition $source -PassThru | Where-Object FullName -EQ $typeName)
if ($probe.Count -ne 1) { throw "Pure probe type not found" }
$type = $probe[0]
$count = $type::Run()
if ($count -ne 25) { throw "Unexpected check count $count" }
Write-Output "PURE_MODIFIER_TESTS=$count/25 PASS (no GUI/input)"
