using System.Runtime.CompilerServices;
using Osmium.Desktop.Settings;

namespace Osmium.Ui.Tests;

/// <summary>
/// In this test assembly only, every password protection is PBKDF2 with the settings' iterations
/// (<see cref="SecuritySettings.UseIterationsForTests"/>), so encrypted renders and jobs derive cheap keys instead of a
/// 1 GiB Argon2id key on every run. Osmium itself never sets the switch (a Desktop test checks that).
/// </summary>
internal static class TestProtection
{
#pragma warning disable CA2255 // The switch must be set before the first test, and only for this test assembly.
    [ModuleInitializer]
    internal static void UseIterationsInTests() => SecuritySettings.UseIterationsForTests = true;
#pragma warning restore CA2255
}
