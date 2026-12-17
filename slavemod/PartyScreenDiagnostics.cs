using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace SlaveSystemPlus
{
    internal static class PartyScreenDiagnostics
    {
        private static bool _written;

        public static void Dump()
        {
            if (_written)
                return;

            _written = true;

            StringBuilder output = new StringBuilder();
            output.AppendLine("=== SlaveSystemPlus PartyScreen diagnostics ===");

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;

                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException exception)
                {
                    types = exception.Types
                        .Where(type => type != null)
                        .Cast<Type>()
                        .ToArray();
                }
                catch (Exception exception)
                {
                    output.AppendLine(
                        "Assembly scan failed: " +
                        assembly.GetName().Name +
                        " | " +
                        exception.GetType().Name);
                    continue;
                }

                foreach (Type type in types)
                {
                    if (type == null || !IsRelevantType(type))
                        continue;

                    output.AppendLine();
                    output.AppendLine("TYPE: " + type.FullName);
                    output.AppendLine(
                        "ASSEMBLY: " + assembly.GetName().Name);
                    output.AppendLine(
                        "BASE: " +
                        (type.BaseType == null
                            ? "<none>"
                            : type.BaseType.FullName));

                    BindingFlags flags =
                        BindingFlags.Public |
                        BindingFlags.NonPublic |
                        BindingFlags.Instance |
                        BindingFlags.Static |
                        BindingFlags.DeclaredOnly;

                    try
                    {
                        foreach (PropertyInfo property
                                 in type.GetProperties(flags))
                        {
                            output.AppendLine(
                                "  PROPERTY: " +
                                property.PropertyType.FullName +
                                " " +
                                property.Name);
                        }

                        bool dumpAllMethods =
                            type.Name.IndexOf(
                                "PartyScreenHelper",
                                StringComparison.OrdinalIgnoreCase) >= 0;

                        foreach (MethodInfo method in type.GetMethods(flags))
                        {
                            if (!dumpAllMethods &&
                                !IsRelevantMethod(method.Name))
                            {
                                continue;
                            }

                            string parameters = string.Join(
                                ", ",
                                method.GetParameters().Select(parameter =>
                                    parameter.ParameterType.FullName +
                                    " " +
                                    parameter.Name));

                            output.AppendLine(
                                "  METHOD: " +
                                method.ReturnType.FullName +
                                " " +
                                method.Name +
                                "(" +
                                parameters +
                                ")");
                        }
                    }
                    catch (Exception exception)
                    {
                        output.AppendLine(
                            "  Member scan failed: " +
                            exception.GetType().Name);
                    }
                }
            }

            string documents = Environment.GetFolderPath(
                Environment.SpecialFolder.MyDocuments);

            string logDirectory = Path.Combine(
                documents,
                "Mount and Blade II Bannerlord",
                "Logs");

            Directory.CreateDirectory(logDirectory);

            string logPath = Path.Combine(
                logDirectory,
                "SlaveSystemPlus_PartyScreenDebug.txt");

            File.WriteAllText(
                logPath,
                output.ToString(),
                new UTF8Encoding(false));
        }

        private static bool IsRelevantType(Type type)
        {
            string name = type.Name;

            return Contains(name, "PartyScreen") ||
                   Contains(name, "PartyCharacter") ||
                   Contains(name, "PartyTroop") ||
                   Contains(name, "PartyMember") ||
                   Contains(name, "PartyRoster");
        }

        private static bool IsRelevantMethod(string name)
        {
            return Contains(name, "Refresh") ||
                   Contains(name, "Initialize") ||
                   Contains(name, "Done") ||
                   Contains(name, "Transfer") ||
                   Contains(name, "OpenScreen");
        }

        private static bool Contains(string value, string part)
        {
            return value.IndexOf(
                part,
                StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}