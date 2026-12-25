using System;
using System.Collections;
using System.Reflection;
using Microsoft.CSharp.RuntimeBinder;
using VsDbgMcp.Contracts;

namespace VsDbgMcp.Host
{
    internal enum NativeArgumentsOutcome
    {
        NotNativeProject,
        Applied,
        Refused
    }

    internal struct NativeArgumentsResult
    {
        public NativeArgumentsOutcome Outcome;
        public string Message;
    }

    internal sealed class NativeLaunchDescription
    {
        public string Flavor { get; set; }
        public string Executable { get; set; }
        public string WorkingDirectory { get; set; }
        public string Arguments { get; set; }
    }

    /// <summary>
    /// Reads and writes launch arguments across Visual Studio's per-debugger C++ rules,
    /// falling back to managed configuration properties only when the project is not C++.
    ///
    /// Visual C++ keeps each debugger flavor in its own MSBuild rule (.vcxproj.user):
    /// WindowsLocalDebugger reads LocalDebuggerCommandArguments, while WindowsRemoteDebugger
    /// reads RemoteDebuggerCommandArguments and ignores the local one. The legacy
    /// VCDebugSettings.CommandArguments property writes only the local setting, so using it
    /// under Remote Windows Debugger silently leaves the remote target's arguments unchanged.
    /// </summary>
    internal static class LaunchSettings
    {
        const string LocalFlavor = "WindowsLocalDebugger";
        const string RemoteFlavor = "WindowsRemoteDebugger";
        const string LinuxFlavor = "LinuxDebugger";
        const string WslFlavor = "LinuxWSLDebugger";
        const string AppHostLocalFlavor = "AppHostLocalDebugger";
        const string UwpRemoteFlavor = "UWPRemoteDebugger";

        /// <summary>
        /// SolutionBuild.StartupProjects carries UniqueName ("SubDir\App.vcxproj"), while
        /// callers and some automation hosts may give Name ("App"). Match either.
        /// </summary>
        public static bool MatchesProject(string startupEntry, string uniqueName, string name)
        {
            if (string.IsNullOrEmpty(startupEntry)) return false;
            return string.Equals(uniqueName, startupEntry, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, startupEntry, StringComparison.OrdinalIgnoreCase);
        }

        public static OpResult ApplyArguments(
            object projectObject,
            string configurationName,
            string platformName,
            string args,
            Func<bool> trySetManagedArguments)
        {
            var native = TrySetNativeArguments(projectObject, configurationName, platformName, args);
            if (native.Outcome == NativeArgumentsOutcome.Applied) return OpResult.Good(null);
            if (native.Outcome == NativeArgumentsOutcome.Refused) return OpResult.Bad(native.Message);

            if (trySetManagedArguments != null && trySetManagedArguments()) return OpResult.Good(null);
            return OpResult.Bad("This project type does not expose debugger arguments.");
        }

        public static NativeArgumentsResult TrySetNativeArguments(
            object projectObject,
            string configurationName,
            string platformName,
            string args)
        {
            if (!FindNativeConfiguration(projectObject, configurationName, platformName, out var vcConfig))
                return new NativeArgumentsResult { Outcome = NativeArgumentsOutcome.NotNativeProject };

            if (vcConfig == null)
                return Refused("No native project configuration matching '" + configurationName + "|" + platformName + "'.");

            var flavor = ResolveFlavor(vcConfig);

            if (EqualsIgnoreCase(flavor, LocalFlavor))
            {
                var rule = TryGetRule(vcConfig, LocalFlavor);
                if (IsAttachEnabled(vcConfig, rule, "LocalDebuggerAttach", allowDebugSettingsFallback: true))
                {
                    return Refused(
                        "The C++ Local Windows Debugger has Attach enabled, so launch attaches to an existing " +
                        "process and ignores command-line arguments. Use attach, or set Attach to No in the " +
                        "project's Debugging properties.");
                }

                if (rule != null)
                {
                    return TrySetRuleProperty(rule, "LocalDebuggerCommandArguments", args, out var error)
                        ? Applied()
                        : Refused("Could not write LocalDebuggerCommandArguments" + FormatError(error));
                }

                var debugSettings = TryGetMember(vcConfig, "DebugSettings", out _);
                string legacyError = null;
                if (debugSettings != null && TrySetMember(debugSettings, "CommandArguments", args, out legacyError))
                    return Applied();

                return Refused("Could not write native debugger arguments" + FormatError(
                    debugSettings == null ? "neither WindowsLocalDebugger rule nor DebugSettings is available" : legacyError));
            }

            if (EqualsIgnoreCase(flavor, RemoteFlavor))
            {
                var rule = TryGetRule(vcConfig, RemoteFlavor);
                if (IsAttachEnabled(vcConfig, rule, "RemoteDebuggerAttach", allowDebugSettingsFallback: rule == null))
                {
                    return Refused(
                        "The C++ Remote Windows Debugger has Attach enabled, so launch attaches to an existing " +
                        "remote process and ignores command-line arguments. Set Attach to No in the project's " +
                        "Debugging properties to launch with arguments.");
                }

                if (rule == null)
                {
                    return Refused(
                        "The C++ Remote Windows Debugger rule ('WindowsRemoteDebugger') is unavailable on " +
                        "configuration '" + configurationName + "|" + platformName +
                        "', so Remote Command Arguments could not be set.");
                }

                return TrySetRuleProperty(rule, "RemoteDebuggerCommandArguments", args, out var error)
                    ? Applied()
                    : Refused("Could not write RemoteDebuggerCommandArguments" + FormatError(error));
            }

            if (EqualsIgnoreCase(flavor, LinuxFlavor) || EqualsIgnoreCase(flavor, WslFlavor))
            {
                var rule = TryGetRule(vcConfig, flavor);
                if (rule == null)
                    return Refused("The C++ debugger rule ('" + flavor + "') is unavailable on configuration '" +
                                   configurationName + "|" + platformName + "'.");

                if (TrySetRuleProperty(rule, "RemoteDebuggerCommandArguments", args, out var error))
                    return Applied();

                if (EqualsIgnoreCase(flavor, LinuxFlavor) &&
                    TrySetRuleProperty(rule, "RemoteExecutableArguments", args, out error))
                {
                    return Applied();
                }

                return Refused("Could not write remote debugger arguments on '" + flavor + "'" + FormatError(error));
            }

            if (EqualsIgnoreCase(flavor, AppHostLocalFlavor) || EqualsIgnoreCase(flavor, UwpRemoteFlavor))
            {
                var rule = TryGetRule(vcConfig, flavor);
                if (rule == null)
                    return Refused("The C++ debugger rule ('" + flavor + "') is unavailable on configuration '" +
                                   configurationName + "|" + platformName + "'.");

                return TrySetRuleProperty(rule, "CommandLineArgs", args, out var error)
                    ? Applied()
                    : Refused("Could not write CommandLineArgs on '" + flavor + "'" + FormatError(error));
            }

            return Refused("The active C++ debugger ('" + flavor + "') does not accept command-line launch arguments.");
        }

        public static NativeLaunchDescription TryDescribe(
            object projectObject,
            string configurationName,
            string platformName)
        {
            if (!FindNativeConfiguration(projectObject, configurationName, platformName, out var vcConfig) || vcConfig == null)
                return null;

            var flavor = ResolveFlavor(vcConfig);
            var rule = TryGetRule(vcConfig, flavor);

            if (EqualsIgnoreCase(flavor, LocalFlavor))
            {
                return new NativeLaunchDescription
                {
                    Flavor = flavor,
                    Executable = ReadRuleOrSetting(vcConfig, rule, "LocalDebuggerCommand", "Command"),
                    WorkingDirectory = ReadRuleOrSetting(vcConfig, rule, "LocalDebuggerWorkingDirectory", "WorkingDirectory"),
                    Arguments = ReadRuleOrSetting(vcConfig, rule, "LocalDebuggerCommandArguments", "CommandArguments")
                };
            }

            if (EqualsIgnoreCase(flavor, RemoteFlavor))
            {
                return new NativeLaunchDescription
                {
                    Flavor = flavor,
                    Executable = ReadRuleOrSetting(vcConfig, rule, "RemoteDebuggerCommand", "RemoteCommand"),
                    WorkingDirectory = ReadRuleOrSetting(vcConfig, rule, "RemoteDebuggerWorkingDirectory", "WorkingDirectory"),
                    Arguments = ReadRuleProperty(rule, "RemoteDebuggerCommandArguments")
                };
            }

            if (EqualsIgnoreCase(flavor, LinuxFlavor) || EqualsIgnoreCase(flavor, WslFlavor))
            {
                return new NativeLaunchDescription
                {
                    Flavor = flavor,
                    Executable = ReadRuleProperty(rule, "RemoteDebuggerCommand") ??
                                 ReadRuleProperty(rule, "RemoteExecutable"),
                    WorkingDirectory = ReadRuleProperty(rule, "RemoteDebuggerWorkingDirectory") ??
                                       ReadRuleProperty(rule, "DebuggerWorkingDirectory") ??
                                       ReadRuleProperty(rule, "RemoteWorkingDirectory"),
                    Arguments = ReadRuleProperty(rule, "RemoteDebuggerCommandArguments") ??
                                ReadRuleProperty(rule, "RemoteExecutableArguments")
                };
            }

            if (EqualsIgnoreCase(flavor, AppHostLocalFlavor) || EqualsIgnoreCase(flavor, UwpRemoteFlavor))
            {
                return new NativeLaunchDescription
                {
                    Flavor = flavor,
                    Arguments = ReadRuleProperty(rule, "CommandLineArgs")
                };
            }

            return new NativeLaunchDescription { Flavor = flavor };
        }

        internal static string ResolveFlavor(object vcConfig)
        {
            var general = TryGetRule(vcConfig, "DebuggerGeneralProperties");
            if (TryGetEvaluatedProperty(general, "DebuggerFlavor", out var fromRule) &&
                !string.IsNullOrWhiteSpace(fromRule))
            {
                return fromRule.Trim();
            }

            if (TryGetEvaluatedProperty(vcConfig, "DebuggerFlavor", out var fromConfig) &&
                !string.IsNullOrWhiteSpace(fromConfig) &&
                !string.Equals(fromConfig.Trim(), "$(DebuggerFlavor)", StringComparison.Ordinal))
            {
                return fromConfig.Trim();
            }

            var evaluatedMacro = TryEvaluate(vcConfig, "$(DebuggerFlavor)");
            if (!string.IsNullOrWhiteSpace(evaluatedMacro) &&
                !string.Equals(evaluatedMacro.Trim(), "$(DebuggerFlavor)", StringComparison.Ordinal))
            {
                return evaluatedMacro.Trim();
            }

            var debugSettings = TryGetMember(vcConfig, "DebugSettings", out _);
            var rawFlavor = TryGetMember(debugSettings, "DebuggerFlavor", out var hasFlavor);
            if (hasFlavor && rawFlavor != null)
            {
                var mapped = MapLegacyFlavor(rawFlavor);
                if (!string.IsNullOrEmpty(mapped)) return mapped;
            }

            return LocalFlavor;
        }

        static string MapLegacyFlavor(object rawFlavor)
        {
            var text = Convert.ToString(rawFlavor)?.Trim();
            if (string.IsNullOrEmpty(text)) return null;

            if (EqualsIgnoreCase(text, "0") || EqualsIgnoreCase(text, "eLocalDebugger") || EqualsIgnoreCase(text, LocalFlavor)) return LocalFlavor;
            if (EqualsIgnoreCase(text, "1") || EqualsIgnoreCase(text, "eRemoteDebugger") || EqualsIgnoreCase(text, RemoteFlavor)) return RemoteFlavor;
            if (EqualsIgnoreCase(text, "2") || EqualsIgnoreCase(text, "eWebSvcDebugger")) return "WebServiceDebugger";
            if (EqualsIgnoreCase(text, "3") || EqualsIgnoreCase(text, "eClusterDebugger")) return "ClusterDebugger";
            if (EqualsIgnoreCase(text, "4") || EqualsIgnoreCase(text, "eWebBrowserDebugger")) return "WebBrowserDebugger";
            if (EqualsIgnoreCase(text, LinuxFlavor)) return LinuxFlavor;
            if (EqualsIgnoreCase(text, WslFlavor)) return WslFlavor;
            if (EqualsIgnoreCase(text, AppHostLocalFlavor)) return AppHostLocalFlavor;
            if (EqualsIgnoreCase(text, UwpRemoteFlavor)) return UwpRemoteFlavor;

            if (rawFlavor is Enum)
            {
                try
                {
                    switch (Convert.ToInt32(rawFlavor))
                    {
                        case 0: return LocalFlavor;
                        case 1: return RemoteFlavor;
                        case 2: return "WebServiceDebugger";
                        case 3: return "ClusterDebugger";
                        case 4: return "WebBrowserDebugger";
                    }
                }
                catch { }
            }

            return text;
        }

        static bool FindNativeConfiguration(
            object projectObject,
            string configurationName,
            string platformName,
            out object matched)
        {
            matched = null;
            if (projectObject == null) return false;

            var configurations = TryGetMember(projectObject, "Configurations", out var hasConfigurations) as IEnumerable;
            if (!hasConfigurations || configurations == null) return false;

            var sawNativeConfiguration = false;
            try
            {
                foreach (var candidate in configurations)
                {
                    if (candidate == null) continue;

                    var nameObj = TryGetMember(candidate, "ConfigurationName", out var hasName);
                    var platformObj = TryGetMember(candidate, "Platform", out var hasPlatform);
                    if (!hasName || !hasPlatform || platformObj == null) continue;

                    var candPlatformObj = TryGetMember(platformObj, "Name", out var hasPlatformName);
                    if (!hasPlatformName) continue;

                    sawNativeConfiguration = true;

                    var candName = Convert.ToString(nameObj);
                    var candPlatform = Convert.ToString(candPlatformObj);
                    if (EqualsIgnoreCase(candName, configurationName) &&
                        EqualsIgnoreCase(candPlatform, platformName))
                    {
                        matched = candidate;
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }

            return sawNativeConfiguration;
        }

        static bool IsAttachEnabled(object vcConfig, object rule, string attachProperty, bool allowDebugSettingsFallback)
        {
            if (TryGetEvaluatedProperty(rule, attachProperty, out var fromRule))
                return IsTrue(fromRule);

            if (!allowDebugSettingsFallback) return false;

            var debugSettings = TryGetMember(vcConfig, "DebugSettings", out _);
            var rawAttach = TryGetMember(debugSettings, "Attach", out var hasAttach);
            return hasAttach && rawAttach != null && IsTrue(Convert.ToString(rawAttach));
        }

        static string ReadRuleOrSetting(object vcConfig, object rule, string ruleProperty, string settingProperty)
        {
            if (TryGetEvaluatedProperty(rule, ruleProperty, out var fromRule))
                return fromRule;

            var debugSettings = TryGetMember(vcConfig, "DebugSettings", out _);
            var raw = TryGetMember(debugSettings, settingProperty, out var hasSetting);
            if (!hasSetting || raw == null) return null;

            var text = Convert.ToString(raw);
            return TryEvaluate(vcConfig, text) ?? text;
        }

        static string ReadRuleProperty(object rule, string propertyName)
        {
            return TryGetEvaluatedProperty(rule, propertyName, out var value) ? value : null;
        }

        static object TryGetRule(object vcConfig, string ruleName)
        {
            if (vcConfig == null || string.IsNullOrEmpty(ruleName)) return null;
            var rules = TryGetMember(vcConfig, "Rules", out var hasRules);
            if (!hasRules || rules == null) return null;

            if (TryInvoke(rules, "Item", new object[] { ruleName }, out var rule, out _))
                return rule;

            try
            {
                dynamic dyn = rules;
                return dyn[ruleName];
            }
            catch (RuntimeBinderException)
            {
                if (TryInvokeInterface(rules, "get_Item", new object[] { ruleName }, out var indexed, out _))
                    return indexed;
            }
            catch
            {
            }

            return null;
        }

        static bool TryGetEvaluatedProperty(object storage, string propertyName, out string value)
        {
            value = null;
            if (storage == null || string.IsNullOrEmpty(propertyName)) return false;

            if (!TryInvoke(storage, "GetEvaluatedPropertyValue", new object[] { propertyName }, out var result, out _))
                return false;

            value = result == null ? "" : Convert.ToString(result);
            return true;
        }

        static bool TrySetRuleProperty(object rule, string propertyName, string propertyValue, out string error)
        {
            error = null;
            if (rule == null)
            {
                error = "rule storage is null";
                return false;
            }

            return TryInvoke(rule, "SetPropertyValue", new object[] { propertyName, propertyValue ?? "" }, out _, out error);
        }

        static string TryEvaluate(object vcConfig, string expression)
        {
            if (vcConfig == null || expression == null) return null;
            return TryInvoke(vcConfig, "Evaluate", new object[] { expression }, out var evaluated, out _) && evaluated != null
                ? Convert.ToString(evaluated)
                : null;
        }

        static object TryGetMember(object target, string memberName, out bool succeeded)
        {
            succeeded = false;
            if (target == null) return null;

            try
            {
                var type = target.GetType();
                if (!IsComObject(type))
                {
                    var prop = FindProperty(type, memberName);
                    if (prop != null && prop.CanRead)
                    {
                        var val = prop.GetValue(target, null);
                        succeeded = true;
                        return val;
                    }
                }

                // Dynamic covers IDispatch COM objects (__ComObject) and IDynamicMetaObjectProvider.
                switch (memberName)
                {
                    case "Configurations":
                        { dynamic d = target; var v = d.Configurations; succeeded = true; return v; }
                    case "ConfigurationName":
                        { dynamic d = target; var v = d.ConfigurationName; succeeded = true; return v; }
                    case "Platform":
                        { dynamic d = target; var v = d.Platform; succeeded = true; return v; }
                    case "Name":
                        { dynamic d = target; var v = d.Name; succeeded = true; return v; }
                    case "Rules":
                        { dynamic d = target; var v = d.Rules; succeeded = true; return v; }
                    case "DebugSettings":
                        { dynamic d = target; var v = d.DebugSettings; succeeded = true; return v; }
                    case "DebuggerFlavor":
                        { dynamic d = target; var v = d.DebuggerFlavor; succeeded = true; return v; }
                    case "Attach":
                        { dynamic d = target; var v = d.Attach; succeeded = true; return v; }
                    case "Command":
                        { dynamic d = target; var v = d.Command; succeeded = true; return v; }
                    case "RemoteCommand":
                        { dynamic d = target; var v = d.RemoteCommand; succeeded = true; return v; }
                    case "WorkingDirectory":
                        { dynamic d = target; var v = d.WorkingDirectory; succeeded = true; return v; }
                    case "CommandArguments":
                        { dynamic d = target; var v = d.CommandArguments; succeeded = true; return v; }
                }
            }
            catch
            {
            }

            return null;
        }

        static bool TrySetMember(object target, string memberName, string value, out string error)
        {
            error = null;
            if (target == null) return false;

            try
            {
                var type = target.GetType();
                if (!IsComObject(type))
                {
                    var prop = FindProperty(type, memberName);
                    if (prop != null && prop.CanWrite)
                    {
                        prop.SetValue(target, value, null);
                        return true;
                    }
                }

                if (memberName == "CommandArguments")
                {
                    dynamic d = target;
                    d.CommandArguments = value;
                    return true;
                }

                error = "member '" + memberName + "' is not writable";
                return false;
            }
            catch (TargetInvocationException ex)
            {
                error = (ex.InnerException ?? ex).Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        static bool TryInvoke(object target, string methodName, object[] args, out object result, out string error)
        {
            result = null;
            error = null;
            if (target == null) return false;

            try
            {
                dynamic d = target;
                switch (methodName)
                {
                    case "Item":
                        result = d.Item((string)args[0]);
                        return true;
                    case "GetEvaluatedPropertyValue":
                        result = d.GetEvaluatedPropertyValue((string)args[0]);
                        return true;
                    case "SetPropertyValue":
                        d.SetPropertyValue((string)args[0], (string)args[1]);
                        return true;
                    case "Evaluate":
                        result = d.Evaluate((string)args[0]);
                        return true;
                }
            }
            catch (RuntimeBinderException ex)
            {
                if (TryInvokeInterface(target, methodName, args, out result, out error))
                    return true;

                error = error ?? ex.Message;
                return false;
            }
            catch (TargetInvocationException ex)
            {
                error = (ex.InnerException ?? ex).Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }

            return TryInvokeInterface(target, methodName, args, out result, out error);
        }

        static bool TryInvokeInterface(object target, string methodName, object[] args, out object result, out string error)
        {
            result = null;
            error = null;
            if (target == null) return false;

            var type = target.GetType();
            if (IsComObject(type)) return false;

            try
            {
                var method = FindMethod(type, methodName, args.Length);
                if (method == null) return false;

                result = method.Invoke(target, args);
                return true;
            }
            catch (TargetInvocationException ex)
            {
                error = (ex.InnerException ?? ex).Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        static PropertyInfo FindProperty(Type type, string name)
        {
            var direct = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (direct != null) return direct;

            foreach (var iface in type.GetInterfaces())
            {
                var prop = iface.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                if (prop != null) return prop;
            }
            return null;
        }

        static MethodInfo FindMethod(Type type, string name, int argCount)
        {
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (string.Equals(method.Name, name, StringComparison.Ordinal) &&
                    method.GetParameters().Length == argCount)
                {
                    return method;
                }
            }

            foreach (var iface in type.GetInterfaces())
            {
                foreach (var method in iface.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (string.Equals(method.Name, name, StringComparison.Ordinal) &&
                        method.GetParameters().Length == argCount)
                    {
                        return method;
                    }
                }
            }
            return null;
        }

        static bool IsComObject(Type type) =>
            string.Equals(type.FullName, "System.__ComObject", StringComparison.Ordinal);

        static bool IsTrue(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var trimmed = value.Trim();
            return EqualsIgnoreCase(trimmed, "true") ||
                   EqualsIgnoreCase(trimmed, "yes") ||
                   string.Equals(trimmed, "1", StringComparison.Ordinal);
        }

        static bool EqualsIgnoreCase(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        static string FormatError(string error) =>
            string.IsNullOrWhiteSpace(error) ? "." : ": " + error;

        static NativeArgumentsResult Applied() =>
            new NativeArgumentsResult { Outcome = NativeArgumentsOutcome.Applied };

        static NativeArgumentsResult Refused(string message) =>
            new NativeArgumentsResult { Outcome = NativeArgumentsOutcome.Refused, Message = message };
    }
}
