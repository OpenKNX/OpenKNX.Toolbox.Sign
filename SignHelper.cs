using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;


namespace OpenKNX.Toolbox.Sign
{
    public class SignHelper
    {
        private static readonly bool IsWindows =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private enum DocumentCategory
        {
            None,
            Catalog,
            Hardware,
            Application
        }
        
        public static async Task ExportKnxprodAsync(string iWorkingDir, string iKnxprodFileName, string lTempXmlFileName, string iXsdFileName, bool iIsDebug, bool iAutoXsd, string iBaggagesDirName = "", CancellationToken token = default, XDocument? iDocument = null)
        {
            Task runner = Task.Run(() => {
                ExportKnxprod(iWorkingDir, iKnxprodFileName, lTempXmlFileName, iXsdFileName, iIsDebug, iAutoXsd, iBaggagesDirName, iDocument);
            }, token);
            await runner;
            if(runner.Exception != null)
                throw runner.Exception;
        }

        // iDocument is the already parsed content of lTempXmlFileName, it is changed here and must not be used afterwards
        public static void ExportKnxprod(string iWorkingDir, string iKnxprodFileName, string lTempXmlFileName, string iXsdFileName, bool iIsDebug, bool iAutoXsd, string iBaggagesDirName, XDocument? iDocument = null)
        {
            string outputFolder = AppDomain.CurrentDomain.BaseDirectory;
            if(Directory.Exists(Path.Combine(outputFolder, "Storage")))
                outputFolder = Path.Combine(outputFolder, "Storage", "Temp");
            else if (!IsWindows)
                outputFolder = Path.Combine(Path.GetTempPath(), "OpenKNXproducer", "Temp");
            else
                outputFolder = Path.Combine(outputFolder, "Temp");

            string mastersFolder = Path.GetFullPath(Path.Combine(outputFolder, "..", "Masters"));
            // each run has its own folder, so several runs at the same time do not influence each other
            outputFolder = Path.Combine(outputFolder, Path.GetRandomFileName());
            // finally is not executed if the program is stopped by Ctrl+C
            ConsoleCancelEventHandler onCancel = (_, _) => DeleteFolder(outputFolder);
            Console.CancelKeyPress += onCancel;
            try
            {
                CreateKnxprod(iWorkingDir, iKnxprodFileName, lTempXmlFileName, iBaggagesDirName, outputFolder, mastersFolder, iDocument);
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                DeleteFolder(outputFolder);
            }
        }

        private static void DeleteFolder(string folder)
        {
            // after Ctrl+C a file might still be in use, so we try it for about 2 seconds
            for (int attempt = 0; attempt < 20 && Directory.Exists(folder); attempt++)
            {
                try
                {
                    Directory.Delete(folder, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // a remaining temporary folder is no reason to fail and must not hide the original error
                    Thread.Sleep(100);
                }
            }
        }

        private static void CreateKnxprod(string iWorkingDir, string iKnxprodFileName, string lTempXmlFileName, string iBaggagesDirName, string outputFolder, string mastersFolder, XDocument? iDocument)
        {
            // the file might be very big, so we read and parse it just once, the caller might have done this already
            XDocument xdoc = iDocument ?? XDocument.Parse(File.ReadAllText(lTempXmlFileName));
            string manuId = GetManuId(xdoc);
            if(string.IsNullOrEmpty(manuId))
            {
                throw new Exception("Could not find ManuId in xml");
            }
            Directory.CreateDirectory(outputFolder);
            Directory.CreateDirectory(Path.Combine(outputFolder, manuId));

            SplitXml(xdoc, outputFolder);

            string iBaggageName = Path.GetFileName(iBaggagesDirName);
            string[] baggageDirs = Directory.GetDirectories(iWorkingDir, "*.baggages");
            if (string.IsNullOrEmpty(iBaggageName))
            {                
                // we derive the baggage name from iKnxprodFileName name
                if(baggageDirs.Length > 1)
                {
                    if (iKnxprodFileName.EndsWith(".knxprod"))
                    {
                        Regex regex1 = new Regex(@"([0-9]{1,2}\.[0-9]{1,2}\.[0-9]{1,2})\.knxprod");
                        if(!regex1.IsMatch(iKnxprodFileName))
                        {
                            // only if the file name does not contain version info
                            iBaggageName = Path.GetFileNameWithoutExtension(iKnxprodFileName) + ".baggages";
                        }
                    }
                }
                else if(baggageDirs.Length == 1)
                {
                    iBaggageName = Path.GetFileName(baggageDirs[0]);
                }
            }

            // Check for Baggages in case no knxprod file is given or it contains version 
            if (baggageDirs.Length > 0)
                if (string.IsNullOrEmpty(iBaggageName) || !baggageDirs.Any(d => Path.GetFileName(d).Contains(iBaggageName, StringComparison.InvariantCultureIgnoreCase)))
                    throw new Exception(string.Format("Could not determine baggage folder '{0}' to copy.", iBaggageName));

            if (!string.IsNullOrEmpty(iBaggageName))
                CopyBaggages(iWorkingDir, iBaggageName, outputFolder, manuId);

            Regex regex = new Regex("http://knx.org/xml/project/([0-9]{2})");
            Match m = regex.Match(xdoc.Root?.Name.NamespaceName ?? "");
            int ns;
            if(m.Success)
                ns = int.Parse(m.Groups[1].Value);
            else
                throw new Exception("NameSpaceVersion konnte nicht ermittelt werden.");

            SignFiles(outputFolder, manuId, ns);
            CheckMaster(outputFolder, ns, mastersFolder).Wait(); // TODO get real nsVersion
            ZipFolder(outputFolder, iKnxprodFileName);
        }

        public static void SignFiles(string outputFolder, string manuId, int ns)
        {
            string iPathETS = FindEtsPath(ns);
            if(string.IsNullOrEmpty(iPathETS))
                throw new Exception("Could not find ETS path for namespace " + ns);
            IDictionary<string, string> applProgIdMappings = new Dictionary<string, string>();
            IDictionary<string, string> applProgHashes = new Dictionary<string, string>();
            IDictionary<string, string> mapBaggageIdToFileIntegrity = new Dictionary<string, string>(50);

            FileInfo hwFileInfo = new FileInfo(Path.Combine(outputFolder, manuId, "Hardware.xml"));
            FileInfo catalogFileInfo = new FileInfo(Path.Combine(outputFolder, manuId, "Catalog.xml"));

            string appFile = "";
            foreach(string file in Directory.GetFiles(Path.Combine(outputFolder, manuId)))
            {
                if(file.Contains("_A-"))
                {
                    appFile = file;
                    break;
                }
            }
            FileInfo appInfo = new FileInfo(appFile);

            ApplicationProgramHasher aph = new ApplicationProgramHasher(appInfo, mapBaggageIdToFileIntegrity, iPathETS, ns, true);
            aph.HashFile();

            applProgIdMappings.Add(aph.OldApplProgId, aph.NewApplProgId);
            if (!applProgHashes.ContainsKey(aph.NewApplProgId))
                applProgHashes.Add(aph.NewApplProgId, aph.GeneratedHashString);

            HardwareSigner hws = new HardwareSigner(hwFileInfo, applProgIdMappings, applProgHashes, iPathETS, ns, true);
            hws.SignFile();
            IDictionary<string, string> hardware2ProgramIdMapping = hws.OldNewIdMappings;

            CatalogIdPatcher cip = new CatalogIdPatcher(catalogFileInfo, hardware2ProgramIdMapping, iPathETS, ns);
            cip.Patch();

            var manuDir = Path.Combine(outputFolder, manuId);

            // macOS/Linux: make the files match the Windows layout before signing.
            if (!IsWindows)
            {
                NormalizeXmlForSigning(manuDir);      // CRLF + UTF-8 BOM
                FlattenBaggagesToBackslash(manuDir);  // "\" relative paths
            }

            XmlSigning.SignDirectory(manuDir, iPathETS);

            // restore real Baggages subdirectories after signing (keeps signature valid)
            if (!IsWindows)
                RestoreBaggagesFromBackslash(manuDir);
        }

        private static void FlattenBaggagesToBackslash(string manuDir)
        {
            string bagDir = Path.Combine(manuDir, "Baggages");
            if (!Directory.Exists(bagDir)) return;

            // "Baggages/AD/00/03/ets.png" -> flat file "Baggages\AD\00\03\ets.png"
            foreach (string file in Directory.GetFiles(bagDir, "*", SearchOption.AllDirectories))
            {
                string flatName = Path.GetRelativePath(manuDir, file).Replace(Path.DirectorySeparatorChar, '\\');
                File.Move(file, Path.Combine(manuDir, flatName), overwrite: true);
            }
            Directory.Delete(bagDir, true);
        }

        // "Baggages\AD\00\03\ets.png" flat files -> real Baggages/AD/00/03/ subdirectories
        private static void RestoreBaggagesFromBackslash(string manuDir)
        {
            foreach (string file in Directory.GetFiles(manuDir))
            {
                string name = Path.GetFileName(file);
                if (!name.Contains('\\')) continue;
                string dest = Path.Combine(manuDir, name.Replace('\\', Path.DirectorySeparatorChar));
                _ = Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest, overwrite: true);
            }
        }

        private static void NormalizeXmlForSigning(string folder)
        {
            foreach (string file in Directory.GetFiles(folder, "*.xml"))
            {
                string text = File.ReadAllText(file);
                text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");  // -> CRLF
                File.WriteAllText(file, text, new System.Text.UTF8Encoding(true));
            }
        }

        public static void ZipFolder(string outputFolder, string outputFile)
        {
            System.IO.Compression.ZipFile.CreateFromDirectory(outputFolder, outputFile);
        }

        /// <summary>
        /// Ensures that outputFolder contains the correct knx_master.xml. Downloaded files are kept in mastersFolder
        /// (default is the folder "Masters" next to outputFolder)
        /// </summary>
        public static async Task CheckMaster(string outputFolder, int ns, string? mastersFolder = null)
        {
            mastersFolder ??= Path.GetFullPath("../Masters", outputFolder);
            string storedMaster = Path.Combine(mastersFolder, $"project-{ns}.xml");
            string outputMaster = Path.Combine(outputFolder, "knx_master.xml");
            if(File.Exists(outputMaster))
            {
                string content = File.ReadAllText(outputMaster);
                if(content.Contains($"http://knx.org/xml/project/{ns}"))
                {
                    //save it
                    if (!File.Exists(storedMaster))
                        StoreMaster(storedMaster, file => File.Copy(outputMaster, file));
                    return;
                }
                File.Delete(outputMaster);
            }

            if (!File.Exists(storedMaster))
            {
                using HttpClient client = new HttpClient();
                string masterXML = await client.GetStringAsync($"https://update.knx.org/data/XML/project-{ns}/knx_master.xml");
                StoreMaster(storedMaster, file => File.WriteAllText(file, masterXML));
            }
            File.Copy(storedMaster, outputMaster);
        }

        // The file gets its final name when it is complete, so other runs never read a partial file
        private static void StoreMaster(string storedMaster, Action<string> writeFile)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storedMaster)!);
            string tempFile = $"{storedMaster}.{Path.GetRandomFileName()}";
            try
            {
                writeFile(tempFile);
                File.Move(tempFile, storedMaster);
            }
            catch (IOException) when (File.Exists(storedMaster))
            {
                // another run was faster, its file is the same
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        private static void SplitXml(XDocument xdoc, string outputFolder)
        {
            //if (ValidateXsd(iWorkingDir, lTempXmlFileName, lTempXmlFileName, iXsdFileName, iAutoXsd)) return 1;

            XNode? lXmlModel = xdoc.FirstNode;
            if (lXmlModel != null && lXmlModel.NodeType == XmlNodeType.ProcessingInstruction)
                lXmlModel.Remove();

            if(xdoc.Root == null)
                throw new Exception("Root element not found in xml");
            string ns = xdoc.Root.Name.NamespaceName;
            XElement? xmanu = xdoc.Root.Element(XName.Get("ManufacturerData", ns))?.Element(XName.Get("Manufacturer", ns));

            if(xmanu == null)
                throw new Exception("Manufacturer element not found in xml");

            string? manuId = xmanu.Attribute("RefId")?.Value;
            XElement? xcata = xmanu.Element(XName.Get("Catalog", ns));
            XElement? xhard = xmanu.Element(XName.Get("Hardware", ns));
            XElement? xappl = xmanu.Element(XName.Get("ApplicationPrograms", ns));
            XElement? xbagg = xmanu.Element(XName.Get("Baggages", ns));

            if(string.IsNullOrEmpty(manuId))
                throw new Exception("Manufacturer Id not found in xml");
            if(xcata == null)
                throw new Exception("Catalog element not found in xml");
            if(xhard == null)
                throw new Exception("Hardware element not found in xml");
            if(xappl == null)
                throw new Exception("ApplicationPrograms element not found in xml");

            List<XElement> xcataL = new List<XElement>();
            List<XElement> xhardL = new List<XElement>();
            List<XElement> xapplL = new List<XElement>();
            List<XElement> xbaggL = new List<XElement>();
            XElement? xlangs = xmanu.Element(XName.Get("Languages", ns));

            if (xlangs != null)
            {
                xlangs.Remove();
                foreach (XElement xTrans in xlangs.Descendants(XName.Get("TranslationUnit", ns)).ToList())
                {
                    DocumentCategory lCategory = GetDocumentCategory(xTrans);
                    switch (lCategory)
                    {
                        case DocumentCategory.Catalog:
                            AddTranslationUnit(xTrans, xcataL, ns);
                            break;
                        case DocumentCategory.Hardware:
                            AddTranslationUnit(xTrans, xhardL, ns);
                            break;
                        case DocumentCategory.Application:
                            AddTranslationUnit(xTrans, xapplL, ns);
                            break;
                        default:
                            throw new Exception("Unknown Translation Type: " + lCategory.ToString());
                    }

                }
            }
            xhard.Remove();
            if (xbagg != null) xbagg.Remove();

            //Save Catalog
            xappl.Remove();
            if (xcataL.Count > 0 && xlangs != null)
            {
                xlangs.Elements().Remove();
                foreach (XElement xlang in xcataL)
                    xlangs.Add(xlang);
                xmanu.Add(xlangs);
            }
            xdoc.Save(Path.Combine(outputFolder, manuId, "Catalog.xml"));
            if (xcataL.Count > 0 && xlangs != null) xlangs.Remove();
            xcata.Remove();

            // Save Hardware
            xmanu.Add(xhard);
            if (xhardL.Count > 0 && xlangs != null)
            {
                xlangs.Elements().Remove();
                foreach (XElement xlang in xhardL)
                    xlangs.Add(xlang);
                xmanu.Add(xlangs);
            }
            xdoc.Save(Path.Combine(outputFolder, manuId, "Hardware.xml"));
            if (xhardL.Count > 0 && xlangs != null) xlangs.Remove();
            xhard.Remove();

            if (xbagg != null)
            {
                // Save Baggages
                xmanu.Add(xbagg);
                if (xbaggL.Count > 0 && xlangs != null)
                {
                    xlangs.Elements().Remove();
                    foreach (XElement xlang in xbaggL)
                        xlangs.Add(xlang);
                    xmanu.Add(xlangs);
                }
                xdoc.Save(Path.Combine(outputFolder, manuId, "Baggages.xml"));
                if (xbaggL.Count > 0 && xlangs != null) xlangs.Remove();
                xbagg.Remove();
            }

            xmanu.Add(xappl);
            if (xapplL.Count > 0 && xlangs != null)
            {
                xlangs.Elements().Remove();
                foreach (XElement xlang in xapplL)
                    xlangs.Add(xlang);
                xmanu.Add(xlangs);
            }
            string? appId = xappl.Elements(XName.Get("ApplicationProgram", ns)).First().Attribute("Id")?.Value;
            if(string.IsNullOrEmpty(appId))
                throw new Exception("ApplicationProgram Id not found in xml");
            xdoc.Save(Path.Combine(outputFolder, manuId, $"{appId}.xml"));
            if (xapplL.Count > 0 && xlangs != null) xlangs.Remove();
        }

        private static void CopyBaggages(string iWorkingDir, string iBaggageName, string outputFolder, string manuId)
        {
            string lSourceBaggageName = Path.Combine(iWorkingDir, iBaggageName);
            var lSourceBaggageDir = new DirectoryInfo(lSourceBaggageName);
            Directory.CreateDirectory(Path.Combine(outputFolder, manuId, "Baggages"));
            if (lSourceBaggageDir.Exists)
                lSourceBaggageDir.DeepCopy(Path.Combine(outputFolder, manuId, "Baggages"));
        }

        private static DocumentCategory GetDocumentCategory(XElement iTranslationUnit)
        {
            DocumentCategory lCategory = DocumentCategory.None;
            string? lId = iTranslationUnit.Attribute("RefId")?.Value;

            if(string.IsNullOrEmpty(lId))
                throw new Exception("RefId not found in TranslationUnit");

            lId = lId.Substring(6);
            if (lId.StartsWith("_A-"))
                lCategory = DocumentCategory.Application;
            else if (lId.StartsWith("_CS-"))
                lCategory = DocumentCategory.Catalog;
            else if (lId.StartsWith("_H-") && lId.Contains("_CI-"))
                lCategory = DocumentCategory.Catalog;
            else if (lId.StartsWith("_H-") && lId.Contains("_P-"))
                lCategory = DocumentCategory.Hardware;
            else if (lId.StartsWith("_H-"))
                lCategory = DocumentCategory.Hardware;

            return lCategory;
        }
        
        private static string GetManuId(XDocument xdoc)
        {
            XElement? xmanu = xdoc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "ManufacturerData")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Manufacturer");
            string manuId = xmanu?.Attribute("RefId")?.Value ?? "";
            if(Regex.IsMatch(manuId, @"^M-[0-9A-F]{4}\z"))
                return manuId;
            return "";
        }

        private static void AddTranslationUnit(XElement iTranslationUnit, List<XElement> iLanguageList, string iNamespaceName)
        {
            // we assume, that here are adding just few TranslationUnits
            // get parent element (Language)
            XElement? lSourceLanguage = iTranslationUnit.Parent;
            if(lSourceLanguage == null)
                throw new Exception("Language element not found in xml");
            string? lSourceLanguageId = lSourceLanguage.Attribute("Identifier")?.Value;
            if(string.IsNullOrEmpty(lSourceLanguageId))
                throw new Exception("Language Identifier not found in xml");
            XElement? lTargetLanguage = iLanguageList.FirstOrDefault(lang => lang.Attribute("Identifier")?.Value == lSourceLanguageId);
            if (lTargetLanguage == null)
            {
                // we create language element
                lTargetLanguage = new XElement(XName.Get("Language", iNamespaceName), new XAttribute("Identifier", lSourceLanguageId));
                iLanguageList.Add(lTargetLanguage);
            }
            iTranslationUnit.Remove();
            lTargetLanguage.Add(iTranslationUnit);
        }
    
        //installation path of a valid ETS instance (only ETS5 or ETS6 supported)
        private static List<string> gPathETS = new List<string> {
            @"C:\Program Files (x86)\ETS6",
            @"C:\Program Files\ETS6",
            @"C:\Program Files (x86)\ETS5",
            @"C:\Program Files\ETS5"
        };

        private static List<EtsVersion> etsVersions = new() {
            new EtsVersion("6.3", 24, false),
            new EtsVersion("6.2", 24, false),
            new EtsVersion("6.1", 23, false),
            new EtsVersion("6.0", 22, false),
            new EtsVersion("5.7", 20, true),
            new EtsVersion("5.6", 14, true),
            new EtsVersion("5.1", 13, true),
            new EtsVersion("5.0", 12, true),
            new EtsVersion("4.0", 11, true),
        };

#nullable enable
        private static EtsVersion? checkEtsPath(string path, int ns)
        {
            if(!File.Exists(System.IO.Path.Combine(path, "Knx.Ets.Xml.ObjectModel.dll"))) return null;
                string versionInfo = FileVersionInfo.GetVersionInfo(System.IO.Path.Combine(path, "Knx.Ets.Xml.ObjectModel.dll")).FileVersion?.Substring(0,3) ?? "0.0";
            
            EtsVersion? vers = etsVersions.FirstOrDefault(v => v.Version == versionInfo);

            if(vers == null) vers = etsVersions.First();
            if(vers.CheckNs(ns)) return vers;
            return null;
        }

        public static string FindEtsPath(int namespaceVersion)
        {
            string binPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bin", "CV");
            if (Directory.Exists(binPath)) {
                foreach(string path in Directory.GetDirectories(binPath).Reverse()) {
                    EtsVersion? ets = checkEtsPath(path, namespaceVersion);
                    if(ets != null) {
                        return path;
                    }
                }
            }

            foreach(string path in gPathETS)
            {
                EtsVersion? ets = checkEtsPath(path, namespaceVersion);
                if(ets != null) {
                    return path;
                }
            }

            return "";
        }
    }
}
#nullable disable