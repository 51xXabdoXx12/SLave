using System.IO; // Keep this for FileStream/Stream
using System.Linq;
using System.Reflection;
using TaleWorlds.Library;
using TaleWorlds.ModuleManager; // Required for ModuleHelper

namespace SlaveSystemPlus
{
    public static class XmlLoader
    {
        public static bool IsModuleEnabled(string moduleId)
        {
            // GetModules returns the list of all loaded modules
            return ModuleHelper.GetModules().Any(m => m.Id == moduleId);
        }

        public static void ApplyDifficulty()
        {
            // Folder names must match the embedded resource folders exactly.
            string folder = "SlaveeNord";

            if (IsModuleEnabled("NavalDLC"))
                WriteEmbeddedXml(folder, "Slavenord.xml");
            else
                DeleteNavalXml();
        }

        // ==== ملفات وحدات العبيد: تُنسخ دائمًا لأن ثقافات الفانيليا ====
        // ==== والوحدات الاحتياطية موجودة دائمًا في اللعبة.           ====

        private static readonly string[] SlaveTroopXmlFiles =
        {
            "SlavesVan.xml",
            "SlavesWomen.xml",
            "SlavesChildren.xml",
            "SlavesFallback.xml"
        };

        /// <summary>
        /// Copies the slave troop XML files into ModuleData on every startup.
        /// They reference only vanilla or neutral cultures, so they are always
        /// safe to load (unlike the NavalDLC-gated Nord file).
        /// </summary>
        public static void ApplySlaveTroopXmls()
        {
            foreach (string fileName in SlaveTroopXmlFiles)
                WriteRootEmbeddedXml(fileName);
        }

        // Root-level files embed as SlaveSystemPlus.<fileName>.
        private static void WriteRootEmbeddedXml(string fileName)
        {
            WriteEmbeddedResource("SlaveSystemPlus." + fileName, fileName);
        }

        // Deletes naval_characters.xml from ModuleData. Safe to call every startup.
        // Without NavalDLC, the file references naval troops that don't exist, which
        // produces the "Null object reference" spam and can break loading.
        public static void DeleteNavalXml()
        {
            try
            {
                string path = GetModuleDataPath("Slavenord.xml");
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { /* never break startup */ }
        }
        private static string GetModuleDataPath(string fileName)
        {
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            DirectoryInfo modRoot = new DirectoryInfo(dllDir).Parent.Parent;
            return Path.Combine(modRoot.FullName, "ModuleData", fileName);
        }
        // Deletes any naval XML this mod may have written to ModuleData. Safe to
        // call every startup — no-ops if the files aren't there. Never throws.
        // The mod's ModuleData directory — same target WriteEmbeddedXml writes to,
        // handling both the Steam Workshop and Nexus/Modules layouts.


        private static void WriteEmbeddedXml(string folder, string fileName)
        {
            WriteEmbeddedResource($"SlaveSystemPlus.{folder}.{fileName}", fileName);
        }

        private static void WriteEmbeddedResource(
            string resourceName,
            string fileName)
        {
            Assembly assembly = Assembly.GetExecutingAssembly();

            using (Stream stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null) return;

                string gameRoot = BasePath.Name;

                // 1. Get the current directory of the DLL
                string dllPath = Path.GetDirectoryName(assembly.Location);
                DirectoryInfo binDir = new DirectoryInfo(dllPath);

                // 2. This is the root folder of your mod (e.g., '3736768674' or 'BetterBanditsPlus')
                DirectoryInfo modRoot = binDir.Parent.Parent;
                string folderName = modRoot.Name;

                string targetFile;

                // 3. IF-ELSE to handle Steam Workshop vs Nexus
                if (folderName == "3736768674")
                {
                    // Steam Path: steamapps\workshop\content\261550\3736768674\ModuleData
                    targetFile = Path.Combine(modRoot.FullName, "ModuleData", fileName);
                }
                else
                {
                    // Nexus Path: Modules\BetterBanditsPlus\ModuleData
                    targetFile = Path.Combine(gameRoot, "Modules", "SlaveSystemPlus", "ModuleData", fileName);
                }

                // --- Common Writing Logic ---
                string directoryPath = Path.GetDirectoryName(targetFile);
                if (!Directory.Exists(directoryPath))
                {
                    Directory.CreateDirectory(directoryPath);
                }

                using (FileStream fs = new FileStream(targetFile, FileMode.Create, FileAccess.Write))
                {
                    stream.CopyTo(fs);
                }
            }
        }
    }
}
