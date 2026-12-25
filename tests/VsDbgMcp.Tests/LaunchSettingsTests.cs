using System;
using System.Collections;
using System.Collections.Generic;
using System.Dynamic;
using VsDbgMcp.Host;
using Xunit;

namespace VsDbgMcp.Tests
{
    public class LaunchSettingsTests
    {
        enum FakeVcDebuggerType
        {
            eLocalDebugger = 0,
            eRemoteDebugger = 1,
            eWebSvcDebugger = 2,
            eClusterDebugger = 3,
            eWebBrowserDebugger = 4
        }

        sealed class FakeRule
        {
            readonly Dictionary<string, string> _properties;
            readonly Func<string, string> _evaluate;

            public FakeRule(Func<string, string> evaluate, params (string Key, string Value)[] definedProperties)
            {
                _evaluate = evaluate ?? (s => s);
                _properties = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (key, value) in definedProperties)
                    _properties[key] = value;
            }

            public string Raw(string name) => _properties[name];

            public string GetEvaluatedPropertyValue(string name)
            {
                if (!_properties.TryGetValue(name, out var raw))
                    throw new InvalidOperationException("Rule is missing the \"" + name + "\" property.");
                return _evaluate(raw ?? "");
            }

            public void SetPropertyValue(string name, string value)
            {
                if (!_properties.ContainsKey(name))
                    throw new InvalidOperationException("Rule is missing the \"" + name + "\" property.");
                _properties[name] = value;
            }
        }

        sealed class FakeRuleCollection
        {
            readonly Dictionary<string, object> _rules = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            public FakeRuleCollection Add(string name, object rule)
            {
                _rules[name] = rule;
                return this;
            }

            public object Item(string name) => _rules.TryGetValue(name, out var rule) ? rule : null;
        }

        /// <summary>
        /// Mirrors Visual Studio's legacy VCDebugSettings shim: CommandArguments reads and
        /// writes only the local rule's LocalDebuggerCommandArguments even when the active
        /// DebuggerFlavor is WindowsRemoteDebugger.
        /// </summary>
        sealed class FakeDebugSettings
        {
            readonly FakeRule _localRule;

            public FakeDebugSettings(FakeRule localRule = null)
            {
                _localRule = localRule;
            }

            public object DebuggerFlavor { get; set; } = FakeVcDebuggerType.eLocalDebugger;
            public bool Attach { get; set; }
            public string Command { get; set; } = "$(TargetPath)";
            public string RemoteCommand { get; set; } = @"C:\remote\app.exe";
            public string WorkingDirectory { get; set; } = "$(ProjectDir)";

            string _commandArguments = "";
            public string CommandArguments
            {
                get => _localRule != null ? _localRule.Raw("LocalDebuggerCommandArguments") : _commandArguments;
                set
                {
                    if (_localRule != null) _localRule.SetPropertyValue("LocalDebuggerCommandArguments", value);
                    else _commandArguments = value;
                }
            }
        }

        sealed class FakePlatform
        {
            public string Name { get; set; } = "x64";
        }

        sealed class FakeVcConfiguration
        {
            readonly Dictionary<string, string> _macros = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["$(ProjectName)"] = "DebugTarget",
                ["$(ProjectDir)"] = @"D:\repo\DebugTarget\",
                ["$(TargetPath)"] = @"D:\repo\x64\Debug\DebugTarget.exe",
                ["$(RemoteDir)"] = @"\\buildbox\share\bin"
            };

            public string ConfigurationName { get; set; } = "Debug";
            public FakePlatform Platform { get; set; } = new FakePlatform();
            public FakeRuleCollection Rules { get; set; }
            public FakeDebugSettings DebugSettings { get; set; }

            public string Evaluate(string text)
            {
                if (text == null) return null;
                var expanded = text;
                foreach (var pair in _macros)
                    expanded = expanded.Replace(pair.Key, pair.Value);
                return expanded;
            }
        }

        sealed class FakeVcProject
        {
            public List<FakeVcConfiguration> Configurations { get; } = new List<FakeVcConfiguration>();
        }

        static (FakeVcProject Project, FakeVcConfiguration Config, FakeRule General, FakeRule Local, FakeRule Remote)
            CreateStandardVcProject(string debuggerFlavor)
        {
            var config = new FakeVcConfiguration();
            var general = new FakeRule(config.Evaluate, ("DebuggerFlavor", debuggerFlavor));
            var local = new FakeRule(config.Evaluate,
                ("LocalDebuggerCommand", "$(TargetPath)"),
                ("LocalDebuggerCommandArguments", "--local-default"),
                ("LocalDebuggerWorkingDirectory", "$(ProjectDir)"),
                ("LocalDebuggerAttach", "false"));
            var remote = new FakeRule(config.Evaluate,
                ("RemoteDebuggerCommand", @"$(RemoteDir)\DebugTarget.exe"),
                ("RemoteDebuggerCommandArguments", "--remote-default"),
                ("RemoteDebuggerWorkingDirectory", "$(RemoteDir)"),
                ("RemoteDebuggerServerName", "BUILDBOX:4026"),
                ("RemoteDebuggerAttach", "false"));

            config.Rules = new FakeRuleCollection()
                .Add("DebuggerGeneralProperties", general)
                .Add("WindowsLocalDebugger", local)
                .Add("WindowsRemoteDebugger", remote);
            config.DebugSettings = new FakeDebugSettings(local)
            {
                DebuggerFlavor = string.Equals(debuggerFlavor, "WindowsRemoteDebugger", StringComparison.OrdinalIgnoreCase)
                    ? FakeVcDebuggerType.eRemoteDebugger
                    : FakeVcDebuggerType.eLocalDebugger
            };

            var project = new FakeVcProject();
            project.Configurations.Add(config);
            return (project, config, general, local, remote);
        }

        [Fact]
        public void Remote_windows_debugger_sets_remote_arguments_without_overwriting_local_arguments()
        {
            var (project, _, _, local, remote) = CreateStandardVcProject("WindowsRemoteDebugger");
            var managedCalled = false;

            var result = LaunchSettings.ApplyArguments(
                project, "Debug", "x64", "--host 10.0.0.5 --target $(ProjectName)",
                () => { managedCalled = true; return true; });

            Assert.True(result.Ok, result.Message);
            Assert.False(managedCalled);
            Assert.Equal("--host 10.0.0.5 --target $(ProjectName)", remote.Raw("RemoteDebuggerCommandArguments"));
            Assert.Equal("--local-default", local.Raw("LocalDebuggerCommandArguments"));

            var described = LaunchSettings.TryDescribe(project, "Debug", "x64");
            Assert.NotNull(described);
            Assert.Equal("WindowsRemoteDebugger", described.Flavor);
            Assert.Equal(@"\\buildbox\share\bin\DebugTarget.exe", described.Executable);
            Assert.Equal(@"\\buildbox\share\bin", described.WorkingDirectory);
            Assert.Equal("--host 10.0.0.5 --target DebugTarget", described.Arguments);
        }

        [Fact]
        public void Local_windows_debugger_sets_local_arguments_without_overwriting_remote_arguments()
        {
            // An unset DebuggerFlavor in a fresh .vcxproj with no .user file defaults to WindowsLocalDebugger.
            var (project, _, _, local, remote) = CreateStandardVcProject("");

            var result = LaunchSettings.ApplyArguments(
                project, "Debug", "x64", "--local-run $(ProjectName)",
                () => false);

            Assert.True(result.Ok, result.Message);
            Assert.Equal("--local-run $(ProjectName)", local.Raw("LocalDebuggerCommandArguments"));
            Assert.Equal("--remote-default", remote.Raw("RemoteDebuggerCommandArguments"));

            var described = LaunchSettings.TryDescribe(project, "Debug", "x64");
            Assert.NotNull(described);
            Assert.Equal("WindowsLocalDebugger", described.Flavor);
            Assert.Equal(@"D:\repo\x64\Debug\DebugTarget.exe", described.Executable);
            Assert.Equal(@"D:\repo\DebugTarget\", described.WorkingDirectory);
            Assert.Equal("--local-run DebugTarget", described.Arguments);
        }

        [Fact]
        public void Remote_flavor_reported_only_via_legacy_DebugSettings_enum_still_updates_remote_rule()
        {
            var (project, config, _, local, remote) = CreateStandardVcProject("");
            config.Rules = new FakeRuleCollection()
                .Add("WindowsLocalDebugger", local)
                .Add("WindowsRemoteDebugger", remote);
            config.DebugSettings.DebuggerFlavor = FakeVcDebuggerType.eRemoteDebugger;

            var result = LaunchSettings.ApplyArguments(project, "Debug", "x64", "--via-enum", () => false);

            Assert.True(result.Ok, result.Message);
            Assert.Equal("--via-enum", remote.Raw("RemoteDebuggerCommandArguments"));
            Assert.Equal("--local-default", local.Raw("LocalDebuggerCommandArguments"));
        }

        [Fact]
        public void Local_configuration_without_Rules_falls_back_to_DebugSettings()
        {
            var config = new FakeVcConfiguration
            {
                Rules = null,
                DebugSettings = new FakeDebugSettings
                {
                    DebuggerFlavor = FakeVcDebuggerType.eLocalDebugger,
                    Command = "$(TargetPath)",
                    WorkingDirectory = "$(ProjectDir)",
                    CommandArguments = "--before"
                }
            };
            var project = new FakeVcProject();
            project.Configurations.Add(config);

            var result = LaunchSettings.ApplyArguments(project, "debug", "X64", "--legacy $(ProjectName)", () => false);

            Assert.True(result.Ok, result.Message);
            Assert.Equal("--legacy $(ProjectName)", config.DebugSettings.CommandArguments);

            var described = LaunchSettings.TryDescribe(project, "debug", "X64");
            Assert.Equal(@"D:\repo\x64\Debug\DebugTarget.exe", described.Executable);
            Assert.Equal(@"D:\repo\DebugTarget\", described.WorkingDirectory);
            Assert.Equal("--legacy DebugTarget", described.Arguments);
        }

        [Fact]
        public void Remote_configuration_without_remote_rule_refuses_rather_than_writing_local_arguments()
        {
            var config = new FakeVcConfiguration
            {
                Rules = null,
                DebugSettings = new FakeDebugSettings
                {
                    DebuggerFlavor = FakeVcDebuggerType.eRemoteDebugger,
                    CommandArguments = "--local-stays"
                }
            };
            var project = new FakeVcProject();
            project.Configurations.Add(config);
            var managedCalled = false;

            var result = LaunchSettings.ApplyArguments(
                project, "Debug", "x64", "--dropped",
                () => { managedCalled = true; return true; });

            Assert.False(result.Ok);
            Assert.False(managedCalled);
            Assert.Contains("WindowsRemoteDebugger", result.Message);
            Assert.Equal("--local-stays", config.DebugSettings.CommandArguments);
        }

        [Fact]
        public void Remote_attach_mode_refuses_arguments_and_does_not_disturb_local_attach_setting()
        {
            var (project, config, _, local, remote) = CreateStandardVcProject("WindowsRemoteDebugger");

            // Leftover local Attach=true in .vcxproj.user must not block a remote launch whose
            // own RemoteDebuggerAttach is false.
            local.SetPropertyValue("LocalDebuggerAttach", "true");
            config.DebugSettings.Attach = true;

            var allowed = LaunchSettings.ApplyArguments(project, "Debug", "x64", "--ok-remotely", () => false);
            Assert.True(allowed.Ok, allowed.Message);
            Assert.Equal("--ok-remotely", remote.Raw("RemoteDebuggerCommandArguments"));

            // Once RemoteDebuggerAttach itself is enabled, passing launch arguments is refused.
            remote.SetPropertyValue("RemoteDebuggerAttach", "true");
            var managedCalled = false;
            var refused = LaunchSettings.ApplyArguments(
                project, "Debug", "x64", "--ignored",
                () => { managedCalled = true; return true; });

            Assert.False(refused.Ok);
            Assert.False(managedCalled);
            Assert.Contains("Attach", refused.Message);
            Assert.Equal("--ok-remotely", remote.Raw("RemoteDebuggerCommandArguments"));
        }

        [Fact]
        public void Local_attach_mode_refuses_arguments()
        {
            var (project, _, _, local, _) = CreateStandardVcProject("WindowsLocalDebugger");
            local.SetPropertyValue("LocalDebuggerAttach", "true");

            var refused = LaunchSettings.ApplyArguments(project, "Debug", "x64", "--ignored", () => true);

            Assert.False(refused.Ok);
            Assert.Contains("Attach", refused.Message);
            Assert.Equal("--local-default", local.Raw("LocalDebuggerCommandArguments"));
        }

        [Fact]
        public void Linux_wsl_and_uwp_remote_flavors_write_their_respective_rule_properties()
        {
            var config = new FakeVcConfiguration();
            var general = new FakeRule(config.Evaluate, ("DebuggerFlavor", "LinuxWSLDebugger"));
            var wsl = new FakeRule(config.Evaluate,
                ("RemoteDebuggerCommand", "/home/dev/app"),
                ("DebuggerWorkingDirectory", "/home/dev"),
                ("RemoteDebuggerCommandArguments", ""));
            var legacyLinux = new FakeRule(config.Evaluate,
                ("RemoteExecutable", "/opt/bin/service"),
                ("RemoteWorkingDirectory", "/opt/bin"),
                ("RemoteExecutableArguments", ""));
            var uwpRemote = new FakeRule(config.Evaluate,
                ("CommandLineArgs", ""));

            config.Rules = new FakeRuleCollection()
                .Add("DebuggerGeneralProperties", general)
                .Add("LinuxWSLDebugger", wsl)
                .Add("LinuxDebugger", legacyLinux)
                .Add("UWPRemoteDebugger", uwpRemote);

            var project = new FakeVcProject();
            project.Configurations.Add(config);

            Assert.True(LaunchSettings.ApplyArguments(project, "Debug", "x64", "--wsl-arg", () => false).Ok);
            Assert.Equal("--wsl-arg", wsl.Raw("RemoteDebuggerCommandArguments"));
            var wslDesc = LaunchSettings.TryDescribe(project, "Debug", "x64");
            Assert.Equal("/home/dev/app", wslDesc.Executable);
            Assert.Equal("/home/dev", wslDesc.WorkingDirectory);
            Assert.Equal("--wsl-arg", wslDesc.Arguments);

            general.SetPropertyValue("DebuggerFlavor", "LinuxDebugger");
            Assert.True(LaunchSettings.ApplyArguments(project, "Debug", "x64", "--gdb-arg", () => false).Ok);
            Assert.Equal("--gdb-arg", legacyLinux.Raw("RemoteExecutableArguments"));
            var linuxDesc = LaunchSettings.TryDescribe(project, "Debug", "x64");
            Assert.Equal("/opt/bin/service", linuxDesc.Executable);
            Assert.Equal("/opt/bin", linuxDesc.WorkingDirectory);
            Assert.Equal("--gdb-arg", linuxDesc.Arguments);

            general.SetPropertyValue("DebuggerFlavor", "UWPRemoteDebugger");
            Assert.True(LaunchSettings.ApplyArguments(project, "Debug", "x64", "--uwp-arg", () => false).Ok);
            Assert.Equal("--uwp-arg", uwpRemote.Raw("CommandLineArgs"));
            Assert.Equal("--uwp-arg", LaunchSettings.TryDescribe(project, "Debug", "x64").Arguments);
        }

        [Fact]
        public void Unsupported_cpp_debugger_flavor_refuses_without_falling_back_to_local_or_managed()
        {
            var (project, _, _, local, _) = CreateStandardVcProject("WebBrowserDebugger");
            var managedCalled = false;

            var result = LaunchSettings.ApplyArguments(
                project, "Debug", "x64", "--url-arg",
                () => { managedCalled = true; return true; });

            Assert.False(result.Ok);
            Assert.False(managedCalled);
            Assert.Contains("WebBrowserDebugger", result.Message);
            Assert.Equal("--local-default", local.Raw("LocalDebuggerCommandArguments"));
        }

        [Fact]
        public void Missing_native_configuration_refuses_without_falling_back_to_managed()
        {
            var (project, _, _, _, _) = CreateStandardVcProject("WindowsRemoteDebugger");
            var managedCalled = false;

            var result = LaunchSettings.ApplyArguments(
                project, "Release", "ARM64", "--arm",
                () => { managedCalled = true; return true; });

            Assert.False(result.Ok);
            Assert.False(managedCalled);
            Assert.Contains("Release|ARM64", result.Message);
        }

        interface IExplicitRuleStorage
        {
            string GetEvaluatedPropertyValue(string propertyName);
            void SetPropertyValue(string propertyName, string propertyValue);
        }

        interface IExplicitCollection
        {
            object Item(string name);
        }

        sealed class ExplicitRuleStorage : IExplicitRuleStorage
        {
            readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);
            public ExplicitRuleStorage(params (string Key, string Value)[] entries)
            {
                foreach (var (k, v) in entries) _values[k] = v;
            }
            public string ValueOf(string name) => _values[name];
            string IExplicitRuleStorage.GetEvaluatedPropertyValue(string propertyName) => _values[propertyName];
            void IExplicitRuleStorage.SetPropertyValue(string propertyName, string propertyValue) => _values[propertyName] = propertyValue;
        }

        sealed class ExplicitRuleCollection : IExplicitCollection
        {
            readonly Dictionary<string, object> _items = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            public ExplicitRuleCollection Add(string name, object item) { _items[name] = item; return this; }
            object IExplicitCollection.Item(string name) => _items.TryGetValue(name, out var item) ? item : null;
        }

        [Fact]
        public void Explicit_interface_rule_implementations_and_dynamic_objects_both_work()
        {
            var general = new ExplicitRuleStorage(("DebuggerFlavor", "WindowsRemoteDebugger"));
            var remote = new ExplicitRuleStorage(
                ("RemoteDebuggerAttach", "false"),
                ("RemoteDebuggerCommand", @"C:\remote\explicit.exe"),
                ("RemoteDebuggerWorkingDirectory", @"C:\remote"),
                ("RemoteDebuggerCommandArguments", ""));
            var rules = new ExplicitRuleCollection()
                .Add("DebuggerGeneralProperties", general)
                .Add("WindowsRemoteDebugger", remote);

            dynamic platform = new ExpandoObject();
            platform.Name = "x64";

            dynamic vcConfig = new ExpandoObject();
            vcConfig.ConfigurationName = "Release";
            vcConfig.Platform = platform;
            vcConfig.Rules = rules;

            dynamic vcProject = new ExpandoObject();
            vcProject.Configurations = new ArrayList { vcConfig };

            var result = LaunchSettings.ApplyArguments((object)vcProject, "Release", "x64", "--explicit-remote", () => false);

            Assert.True(result.Ok, result.Message);
            Assert.Equal("--explicit-remote", remote.ValueOf("RemoteDebuggerCommandArguments"));
            var described = LaunchSettings.TryDescribe((object)vcProject, "Release", "x64");
            Assert.Equal(@"C:\remote\explicit.exe", described.Executable);
            Assert.Equal("--explicit-remote", described.Arguments);
        }

        [Fact]
        public void Non_native_projects_fall_back_to_managed_StartArguments_and_startup_matching_accepts_UniqueName()
        {
            string managedArgs = null;
            var nonNativeProjectObject = new { References = new string[0] };

            var applied = LaunchSettings.ApplyArguments(
                nonNativeProjectObject, "Debug", "AnyCPU", "--managed",
                () => { managedArgs = "--managed"; return true; });
            Assert.True(applied.Ok);
            Assert.Equal("--managed", managedArgs);

            var unsupported = LaunchSettings.ApplyArguments(null, "Debug", "AnyCPU", "--none", () => false);
            Assert.False(unsupported.Ok);
            Assert.Equal("This project type does not expose debugger arguments.", unsupported.Message);

            // SolutionBuild.StartupProjects[0] reports UniqueName ("DebugTarget\DebugTarget.vcxproj")
            // while Project.Name is "DebugTarget"; both must match.
            Assert.True(LaunchSettings.MatchesProject(@"DebugTarget\DebugTarget.vcxproj", @"DebugTarget\DebugTarget.vcxproj", "DebugTarget"));
            Assert.True(LaunchSettings.MatchesProject("DebugTarget", @"DebugTarget\DebugTarget.vcxproj", "DebugTarget"));
            Assert.False(LaunchSettings.MatchesProject(@"Other\Other.vcxproj", @"DebugTarget\DebugTarget.vcxproj", "DebugTarget"));
        }
    }
}
