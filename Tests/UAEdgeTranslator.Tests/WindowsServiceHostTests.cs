namespace Opc.Ua.Edge.Translator.Tests
{
    using Microsoft.Win32;
    using System;
    using System.IO;
    using Xunit;

    public class WindowsServiceHostTests
    {
        [Fact]
        public void PrepareProcess_outside_a_service_keeps_the_working_directory()
        {
            string before = Directory.GetCurrentDirectory();

            WindowsServiceHost.PrepareProcess();

            Assert.False(WindowsServiceHost.IsWindowsService);
            Assert.Equal(before, Directory.GetCurrentDirectory());
        }

        [Fact]
        public void ApplyEnvironment_without_key_applies_nothing()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.Equal(0, WindowsServiceHost.ApplyEnvironment(null));
        }

        [Fact]
        public void ApplyEnvironment_sets_string_values_and_skips_empty_and_non_string_values()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            string suffix = Guid.NewGuid().ToString("N");
            string keyPath = @"Software\OPC Foundation\UA Edge Translator Tests\" + suffix;
            string set = "UAEDGE_TEST_SET_" + suffix;
            string expanded = "UAEDGE_TEST_EXPAND_" + suffix;
            string empty = "UAEDGE_TEST_EMPTY_" + suffix;
            string number = "UAEDGE_TEST_DWORD_" + suffix;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    key.SetValue(string.Empty, "default value is ignored");
                    key.SetValue(set, "value");
                    key.SetValue(expanded, "%SystemRoot%\\x", RegistryValueKind.ExpandString);
                    key.SetValue(empty, string.Empty);
                    key.SetValue(number, 1, RegistryValueKind.DWord);
                }

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath))
                {
                    Assert.Equal(2, WindowsServiceHost.ApplyEnvironment(key));
                }

                Assert.Equal("value", Environment.GetEnvironmentVariable(set));
                Assert.Equal(Environment.GetEnvironmentVariable("SystemRoot") + "\\x", Environment.GetEnvironmentVariable(expanded));
                Assert.Null(Environment.GetEnvironmentVariable(empty));
                Assert.Null(Environment.GetEnvironmentVariable(number));
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\OPC Foundation\UA Edge Translator Tests", throwOnMissingSubKey: false);
                Environment.SetEnvironmentVariable(set, null);
                Environment.SetEnvironmentVariable(expanded, null);
            }
        }
    }
}
