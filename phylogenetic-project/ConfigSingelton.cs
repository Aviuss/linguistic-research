using System;
using System.Collections.Concurrent;
using ArgsParser;
using phylogenetic_project.JobPresets;
using phylogenetic_project.Persistance;

namespace phylogenetic_project;

public sealed class ConfigSingelton
{
    public IJobPreset? jobPreset = null;

    private string[] args = [];
    private string outputFolderPath = null!;
    private bool noPython = false;
    private IGetChapter? inputStruct = null;
    private List<int>? bookIdbs = null;
    private List<int>? chapters = null;
    private string? job = null;
    private string? inputType = null;
    private string? inputTypePath = null;
    private string? inputTypeId = null;
    private uint parallelWorkers = 1;

    private ConcurrentDictionary<int, string>? mapIdbToName = null;
    private LanguageRulesWrapper? languageRulesWrapper = null;
    private IpaCustomLetterDistance? ipaCustomLetterDistanceDict = null;
    private int? randomIpaIterations = null;
    private NormalizationRules? normalizationRules = null;
    private string inputFilesHash = null!;

    private static ConfigSingelton instance = null!;
    private static object creationLock = new();
    private static object passArgsLock = new();
    private List<IDisposable> disposables = [];
    private ConfigSingelton() {}
    private CacheDB? cachedb = null;

    public void PassArgs(string[] args)
    {
        lock (passArgsLock)
        {
            instance.args = args;

            var indent = 2;
            var parser = new Parser(args)
                .RequiresOption<string>("job", "Job which script needs to perform")
                .RequiresOption<string>("input-type", "Type of input for IGetChapter")
                .RequiresOption<string>("input-type-path", "Path of input for IGetChapter")
                .RequiresOption<string>("input-type-id", "Resource identifier for IGetChapter")
                .RequiresOption<string>("output-folder-path", "Path of Program's output")
                .RequiresOption<string>("book-idbs", "Idb's of books to analyze from input")
                .RequiresOption<string>("chapters", "Chapters of books to analyze from input")
                .SupportsOption<string>("ipa-rules", "Path to ipa rules json")
                .SupportsOption<string>("ipa-rules-id", "Identifyier defining ipa rules resource for valid caching")
                .SupportsOption<string>("cache-path", "Path to cache (if not present, it will be created)")
                .SupportsOption<string>("custom-ipa-distance", "Path to custom ipa distance")
                .SupportsOption<string>("custom-ipa-distance-id", "Id for custom ipa distance")
                .SupportsOption<string>("map-idb-to-name", "Path to map to idb json file")
                .SupportsOption<string>("normalization-rules", "Path to text normalization rules json")
                .SupportsOption<string>("normalization-rules-id", "Identifyier defining normalization rules resource for valid caching")
                .SupportsOption<int>("random-ipa-iterations", "Number of iterations for random iteration job")
                .SupportsOption<uint>("parallel-workers", "Number of parallel executions. Default is 1.", 1)
                .SupportsOption<string>("verbose", "Writes verbose.log (or logs folder) with every pipeline step into the results folder. Level: normal or high")
                .SupportsFlag("no-python", "Disables python scripts")
                .Parse();
            
            if (parser.HasErrors)
            {
                parser.ShowErrors(indent, "Issues:");
                throw new Exception("Error in provided args.");
            }

            instance.job = parser.GetOption<string>("job");
            instance.inputType = parser.GetOption<string>("input-type");
            instance.inputTypePath = parser.GetOption<string>("input-type-path");
            instance.inputTypeId = parser.GetOption<string>("input-type-id");
            instance.outputFolderPath = parser.GetOption<string>("output-folder-path");
            ArgumentNullException.ThrowIfNull(instance.outputFolderPath);
            Directory.CreateDirectory(instance.outputFolderPath);

            instance.bookIdbs = parser.GetOption<string>("book-idbs").Split(",").Select(x => Int32.Parse(x)).ToList();
            instance.bookIdbs.Sort();
            instance.chapters = parser.GetOption<string>("chapters").Split(",").Select(x => Int32.Parse(x)).ToList();
            instance.chapters.Sort();
            instance.noPython = parser.IsFlagProvided("no-python");
            instance.parallelWorkers = parser.GetOption<uint>("--parallel-workers");
            
            string? ipaRulesPath = parser.GetOption<string>("ipa-rules");
            string? ipaRulesId = parser.GetOption<string>("ipa-rules-id");    
            if (ipaRulesPath != null && ipaRulesId != null)
            {
                instance.languageRulesWrapper = new Persistance.LanguageRulesWrapper(ipaRulesPath, ipaRulesId);
            }

            string? customIpaDistancePath = parser.GetOption<string>("custom-ipa-distance");
            string? customIpaDistanceId = parser.GetOption<string>("custom-ipa-distance-id");
            if (customIpaDistancePath != null && customIpaDistanceId != null)
            {
                instance.ipaCustomLetterDistanceDict = new Persistance.IpaCustomLetterDistance(customIpaDistancePath, customIpaDistanceId);
            }

            string? mapIdbToNameFilePath = parser.GetOption<string>("map-idb-to-name");
            if (mapIdbToNameFilePath != null)
            {
                instance.mapIdbToName = Persistance.MapIdbToName.ReadFromFile(mapIdbToNameFilePath);
            }

            string? normalizationRulesPath = parser.GetOption<string>("normalization-rules");
            string? normalizationRulesId = parser.GetOption<string>("normalization-rules-id");
            if ((normalizationRulesPath == null) != (normalizationRulesId == null))
            {
                throw new Exception("--normalization-rules and --normalization-rules-id must be provided together.");
            }
            if (normalizationRulesPath != null && normalizationRulesId != null)
            {
                instance.normalizationRules = new Persistance.NormalizationRules(normalizationRulesPath, normalizationRulesId);
            }

            instance.randomIpaIterations = parser.GetOption<int>("random-ipa-iterations");
            if (instance.randomIpaIterations == 0)
            {
                instance.randomIpaIterations = null;
            }

            instance.inputFilesHash = StaticMethods.Hashing.Combine(
                ("ipa-rules", ipaRulesPath == null ? "" : StaticMethods.Hashing.HashFile(ipaRulesPath)),
                ("custom-ipa-distance", customIpaDistancePath == null ? "" : StaticMethods.Hashing.HashFile(customIpaDistancePath)),
                ("normalization-rules", normalizationRulesPath == null ? "" : StaticMethods.Hashing.HashFile(normalizationRulesPath))
            );

            StaticMethods.VerboseLog.Configure(parser.GetOption<string>("verbose"), instance.mapIdbToName);

            string? cacheDbPath = parser.GetOption<string>("cache-path");
            if (cacheDbPath != null)
            {
                cachedb = new CacheDB(cacheDbPath);
                this.disposables.Add(cachedb);
            }

            instance.LoadInputType();
            instance.ApplyNormalizationRules();
            instance.ValidateChapters();
            instance.LoadJobPreset();
        }
    }

    private void LoadInputType()
    {
        ArgumentNullException.ThrowIfNull(this.inputType);
        ArgumentNullException.ThrowIfNull(this.inputTypePath);
        ArgumentNullException.ThrowIfNull(this.inputTypeId);

        if (this.inputType == "sql")
        {
            GetChapterFromSqlite sqlResource = new(
                dbPath: this.inputTypePath,
                resourceId: this.inputTypeId
            );

            this.disposables.Add(sqlResource);
            this.inputStruct = sqlResource;
            return;
        } else if (this.inputType == "json") {
            this.inputStruct = new Persistance.GetChapterFromJson(
                dataPath: this.inputTypePath,
                resourceId: this.inputTypeId
            );
            return;
        }

        throw new Exception("wrong inputType type. Can be only \"sql\" or \"json\" ");
    }

    private void ApplyNormalizationRules()
    {
        ArgumentNullException.ThrowIfNull(this.inputStruct);

        if (this.normalizationRules != null)
        {
            this.inputStruct = new Persistance.GetChapterNormalized(this.inputStruct, this.normalizationRules);
        }
    }

    private void ValidateChapters()
    {
        ArgumentNullException.ThrowIfNull(this.inputStruct);
        ArgumentNullException.ThrowIfNull(this.chapters);
        ArgumentNullException.ThrowIfNull(this.bookIdbs);

        foreach (int bookIdb in this.bookIdbs)
        {
            foreach (int chapter in this.chapters)
            {
                if (string.IsNullOrWhiteSpace(this.inputStruct.GetChapter(bookIdb, chapter)))
                {
                    throw new Exception($"Chapter {chapter} of book {bookIdb} is empty in \"{this.inputStruct.resourceId}\".");
                }
            }
        }
    }

    private void LoadJobPreset()
    {
        ArgumentNullException.ThrowIfNull(this.inputStruct);
        ArgumentNullException.ThrowIfNull(this.chapters);
        ArgumentNullException.ThrowIfNull(this.bookIdbs);

        string timeNow = DateTime.UtcNow.ToString("yyyy.MM.dd_HHmmss");
        
        switch (job)
        {
            case "phylogenetic-tree-standard-text":
                this.jobPreset = new JobPresets.Collection.StandardLevenshtein(
                    getChapterConstruct: this.inputStruct,
                    chapters: this.chapters,
                    bookIDBs: this.bookIdbs,
                    outputResultPath: Path.Combine(this.outputFolderPath, "results", "phylogenetic-tree-standard-text", timeNow),
                    noPython: this.noPython,
                    mapIdbToName: mapIdbToName
                );
                return;

            case "phylogenetic-tree-ipa-singular-choice":
                ArgumentNullException.ThrowIfNull(this.languageRulesWrapper);
                
                if (this.ipaCustomLetterDistanceDict == null)
                {
                    this.jobPreset = new JobPresets.Collection.IPAFirstSingularChoiceLevenshtein(
                        getChapterConstruct: this.inputStruct,
                        chapters: this.chapters,
                        bookIDBs: this.bookIdbs,
                        outputResultPath: Path.Combine(this.outputFolderPath, "results", "phylogenetic-tree-ipa-singular-choice", timeNow),
                        languageRulesWrapper: this.languageRulesWrapper,
                        noPython: this.noPython,
                        mapIdbToName: mapIdbToName
                    );    
                } else
                {
                    this.jobPreset = new JobPresets.Collection.IPAFirstSingularChoiceLevenshteinWithCusomIpaDistancePreset(
                        getChapterConstruct: this.inputStruct,
                        chapters: this.chapters,
                        bookIDBs: this.bookIdbs,
                        outputResultPath: Path.Combine(this.outputFolderPath, "results", "phylogenetic-tree-ipa-singular-choice w custom-ipa-distance", timeNow),
                        languageRulesWrapper: this.languageRulesWrapper,
                        ipaLetterDistanceDict: this.ipaCustomLetterDistanceDict,
                        noPython: this.noPython,
                        mapIdbToName: mapIdbToName
                    );
                }
                return;

            case "phylogenetic-tree-ipa-random-choice":
                ArgumentNullException.ThrowIfNull(this.languageRulesWrapper);
                _ = this.randomIpaIterations ?? throw new ArgumentNullException(nameof(this.randomIpaIterations));
                
                if (this.ipaCustomLetterDistanceDict == null)
                {
                    this.jobPreset = new JobPresets.Collection.IPARandomChoiceLevenshteinAveragedPreset(
                        getChapterConstruct: this.inputStruct,
                        chapters: this.chapters,
                        bookIDBs: this.bookIdbs,
                        outputResultPath: Path.Combine(this.outputFolderPath, "results", "phylogenetic-tree-ipa-random-choice", timeNow),
                        languageRulesWrapper: this.languageRulesWrapper,
                        randomSize: this.randomIpaIterations.Value,
                        noPython: this.noPython,
                        mapIdbToName: mapIdbToName
                    );    

                } else {
                    this.jobPreset = new JobPresets.Collection.IPARandomChoiceLevenshteinAveragedWithCusomIpaDistancePreset(
                        getChapterConstruct: this.inputStruct,
                        chapters: this.chapters,
                        bookIDBs: this.bookIdbs,
                        outputResultPath: Path.Combine(this.outputFolderPath, "results", "phylogenetic-tree-ipa-random-choice w custom-ipa-distance", timeNow),
                        languageRulesWrapper: this.languageRulesWrapper,
                        ipaLetterDistanceDict: this.ipaCustomLetterDistanceDict,
                        randomSize: this.randomIpaIterations.Value,
                        parallelExecution: this.parallelWorkers,
                        noPython: this.noPython,
                        mapIdbToName: mapIdbToName,
                        cachedb: this.cachedb,
                        inputFilesHash: this.inputFilesHash
                    );
                }
                return;

            case "experimentation":
                ArgumentNullException.ThrowIfNull(this.languageRulesWrapper);
                ArgumentNullException.ThrowIfNull(this.ipaCustomLetterDistanceDict);

                this.jobPreset = new phylogenetic_project.JobPresets.Collection.Experimentation(
                    getChapterConstruct: this.inputStruct,
                    chapters: this.chapters,
                    bookIDBs: this.bookIdbs,
                    outputResultPath: Path.Combine(this.outputFolderPath, "results", "experimentation", timeNow),
                    languageRulesWrapper: this.languageRulesWrapper,
                    ipaLetterDistanceDict: this.ipaCustomLetterDistanceDict,
                    threshold: (decimal)0.95,
                    parallelWorkers: this.parallelWorkers,
                    supportiveMergeCount: 2,
                    supportiveThresholdLoosening: (decimal)0.02,
                    mapIdbToName: mapIdbToName
                );
                return;

            case "analyze-missing-letters-from-ipa-rules":
                ArgumentNullException.ThrowIfNull(this.languageRulesWrapper);

                this.jobPreset = new phylogenetic_project.JobPresets.Collection.AnalyzeMissingLettersFromIpaRules(
                        getChapterConstruct: this.inputStruct,
                        chapters: this.chapters,
                        bookIDBs: this.bookIdbs,
                        outputResultPath: Path.Combine(this.outputFolderPath, "results", "analyze-missing-letters-from-ipa-rules", timeNow),
                        languageRulesWrapper: this.languageRulesWrapper,
                        ipaLetterDistanceDict: this.ipaCustomLetterDistanceDict,
                        mapIdbToName: mapIdbToName
                );
                return;


            default:
                throw new Exception("wrong job type. Check documentation for job input.");
        }
    }

    public void Dispose()
    {
        foreach (IDisposable item in this.disposables)
        {
            item.Dispose();
        }
    }

    public static ConfigSingelton Instance
    {
        get
        {
            lock (creationLock)
            {
                if (instance == null)
                {
                    instance = new ConfigSingelton();
                }
                return instance;
            }
        }
    }
}