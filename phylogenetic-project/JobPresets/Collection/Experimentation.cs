using System;
using System.Text;
using System.Text.RegularExpressions;
using phylogenetic_project.Algorithms;
using phylogenetic_project.JobPresets;
using phylogenetic_project.Persistance;

namespace phylogenetic_project.JobPresets.Collection;

public class Experimentation: IJobPreset
{
    private IGetChapter getChapterConstruct;
    private List<int> chapters;
    private List<int> bookIDBs;
    private string outputResultPath;
    private LanguageRulesWrapper languageRulesWrapper;
    private IpaCustomLetterDistance ipaLetterDistanceDict;
    private decimal threshold; //values should be >= than this
    private int randomIpaSize = 10;
    private uint parallelWorkers = 16;
    private uint supportiveMergeCount = 2;
    private decimal supportiveThresholdLoosening = 0; //merge threshold is lowered by this much for every shared element
    private int iteration = 0;
    private IDictionary<int, string>? mapIdbToName = null;

    private string IterationLog => $"iteration-{this.iteration}";

    record Element(string text, int idb) : IComparable<Element>
    {
        public int CompareTo(Element? other)
        {
            if (other is null)
                return 1;
            int byIdb = idb.CompareTo(other.idb);
            return byIdb != 0 ? byIdb : string.CompareOrdinal(text, other.text);
        }
    }


    public Experimentation(
        IGetChapter getChapterConstruct,
        List<int> chapters,
        List<int> bookIDBs,
        string outputResultPath,
        Persistance.LanguageRulesWrapper languageRulesWrapper,
        IpaCustomLetterDistance ipaLetterDistanceDict,
        decimal threshold,
        int randomIpaSize = 10,
        uint parallelWorkers = 2,
        uint supportiveMergeCount = 2,
        decimal supportiveThresholdLoosening = 0,
        IDictionary<int, string>? mapIdbToName = null
    )
    {
        this.getChapterConstruct = getChapterConstruct;
        this.chapters = chapters;
        this.bookIDBs = bookIDBs;
        this.outputResultPath = outputResultPath;
        this.languageRulesWrapper = languageRulesWrapper;
        this.threshold = threshold;
        this.ipaLetterDistanceDict = ipaLetterDistanceDict;
        this.randomIpaSize = randomIpaSize;
        this.parallelWorkers = parallelWorkers;
        this.supportiveMergeCount = supportiveMergeCount;
        this.supportiveThresholdLoosening = supportiveThresholdLoosening;
        this.mapIdbToName = mapIdbToName;
    }

    public void Start()
    {
        Console.WriteLine("Experiment!");
        using var verboseLog = StaticMethods.VerboseLog.OpenFolder(this.outputResultPath);
        StaticMethods.ConsoleProgress.Start(chapters.Count * 100);
        
        object locker = new object();
        List<List<Element>> listOfCliques = [];

        Parallel.ForEach(
            Enumerable.Range(0, chapters.Count),
            new ParallelOptions { MaxDegreeOfParallelism = (int)this.parallelWorkers },
            idx_chapter =>
            {
                var chapterClique = GetChapterCliques(chapters[idx_chapter]);
                lock (locker)
                {
                    listOfCliques.AddRange(chapterClique);
                }
            }
        );

        StaticMethods.VerboseLog.WriteNormal("iterations-summary", $"""
            iteration 0: initial cliques of all chapters, before the first merge
            new cliques: merge results which were not in the list before, alone or inside a bigger clique
            elements: sum of clique sizes after removing subsets (one word can be in many cliques)
            unique elements: {listOfCliques.SelectMany(clique => clique).Distinct().Count()} (different (word, idb) pairs, the same in every iteration)

            {"iteration",9} | {"new cliques",11} | {"cliques after merge",19} | {"after removing duplicates",25} | {"after removing subsets",22} | {"elements",8}
            """);

        int mergedCount = listOfCliques.Count;
        listOfCliques = listOfCliques.Distinct(new ListElementComparer()).ToList();
        int distinctCount = listOfCliques.Count;
        listOfCliques = RemoveSubsets(listOfCliques);
        LogSummary(0, mergedCount, distinctCount, listOfCliques);
        
        int newCliques;

        do
        {
            this.iteration++;
            newCliques = MergeChapterCliques(listOfCliques);
            mergedCount = listOfCliques.Count;

            listOfCliques = listOfCliques.Distinct(new ListElementComparer()).ToList();
            distinctCount = listOfCliques.Count;
            listOfCliques = RemoveSubsets(listOfCliques);
            LogSummary(newCliques, mergedCount, distinctCount, listOfCliques);
                
        } while (newCliques > 0);


        listOfCliques = listOfCliques.OrderByDescending(e => e.Count).ToList();
        listOfCliques.ForEach(clique => clique.Sort());

        StringBuilder results = new();
        results.Append($"Len: {listOfCliques.Count}\n");
        foreach (var clique in listOfCliques)
        {
            results.Append($"{FormatClique(clique)}\n\n");
        }

        Console.WriteLine(results.ToString());

        StaticMethods.SaveTemporaryResults.Save(this.outputResultPath, new (string, string)[]
        {
            ("cliques.txt", results.ToString()),
            ("cliques.nex", FormatNexus(listOfCliques)),
            ("config.txt", $"""
            job: experimentation
            
            input-id: {getChapterConstruct.resourceId}
            ipa-rules-id: {languageRulesWrapper.resourceId}
            custom-ipa-distance: {this.ipaLetterDistanceDict.resourceId}
            book-idbs: {string.Join(", ", bookIDBs.Select(idb => idb.ToString()))}
            chapters: {string.Join(", ", chapters.Select(chap => chap.ToString()))}
            random-size: {this.randomIpaSize}
            threshold: {this.threshold}
            supportive-merge-count: {this.supportiveMergeCount}
            supportive-threshold-loosening: {this.supportiveThresholdLoosening}
            nexus-ascertainment-columns: {this.bookIDBs.Distinct().Count() + 1} (first columns of cliques.nex, set it as excludeto in the BEAST XML)
            """)
        });
    }
    
    private int MergeChapterCliques(List<List<Element>> listOfCliques)
    {
        StaticMethods.VerboseLog.WriteHigh(IterationLog, "=== MERGED CLIQUES ===\n");

        bool[] used = new bool[listOfCliques.Count];
        object usedLocker = new object();
        List<List<Element>> addedNewElements = [];
        object addLocker = new object();
        StaticMethods.ConsoleProgress.Start(100);

        Parallel.ForEach(
            Enumerable.Range(0, listOfCliques.Count),
            new ParallelOptions { MaxDegreeOfParallelism = (int)this.parallelWorkers },
            i =>
            {
                MergeWithSimilarClique(i, listOfCliques, used, usedLocker, addedNewElements);
                StepProgress(i, listOfCliques.Count, $"MergeChapterCliques() | iteration: {this.iteration}");
            }
        );

        // merging can give cliques which are already in the list, counting them would make the loop endless
        int newCliques = addedNewElements.Count(added => !listOfCliques.Any(existing => added.All(existing.Contains)));
        listOfCliques.AddRange(addedNewElements);
        return newCliques;
    }

    private void MergeWithSimilarClique(
        int i,
        List<List<Element>> listOfCliques,
        bool[] used,
        object usedLocker,
        List<List<Element>> addedNewElements
    )
    {
        lock (usedLocker)
        {
            if (used[i])
                return;
        }

        int[] order = Enumerable.Range(i + 1, listOfCliques.Count - i - 1).ToArray();
        Random.Shared.Shuffle(order);

        foreach (int j in order)
        {
            lock (usedLocker)
            {
                if (used[i])
                    return;
                if (used[j])
                    continue;
            }

            if (!MergeEssentialCheck(listOfCliques[i], listOfCliques[j], out var finder))
                continue;

            lock (usedLocker)
            {
                if (used[i])
                    return;
                if (used[j])
                    continue;

                used[i] = true;
                used[j] = true;
            }

            AddMergedCliques(finder, listOfCliques[i], listOfCliques[j], addedNewElements);
            return;
        }
    }

    private bool MergeEssentialCheck(
        List<Element> clique1,
        List<Element> clique2,
        out Algorithms.CliqueFinder<Element> finder
    )
    {
        finder = new Algorithms.CliqueFinder<Element>();
        
        int supportiveElements = 0;

        foreach (Element c1 in clique1)
        {
            foreach (Element c2 in clique2)
            {
                if (c1 != c2)
                    continue;

                supportiveElements++;
            }
        }
        if (supportiveElements < this.supportiveMergeCount)
        {
            return false;
        }

        decimal mergeThreshold = this.threshold - this.supportiveThresholdLoosening * supportiveElements;

        foreach (Element c1 in clique1)
        {
            foreach (Element c2 in clique2)
            {
                if (c1 == c2)
                    continue;

                var sim = CalculateSimilarity(c1, c2);
                if (sim >= mergeThreshold)
                {
                    finder.Add((c1, c2));
                }
            }
        }

        return finder.GetGraphCount() > 0;
    }

    private void AddMergedCliques(
        Algorithms.CliqueFinder<Element> finder,
        List<Element> clique1,
        List<Element> clique2,
        List<List<Element>> addedNewElements
    )
    {
        for (int ii = 0; ii < clique1.Count; ii++)
        {
            for (int jj = 0; jj < clique1.Count; jj++)
            {
                if (ii != jj)
                {
                    finder.Add((clique1[ii], clique1[jj]));
                }
            }   
        }
        
        for (int ii = 0; ii < clique2.Count; ii++)
        {
            for (int jj = 0; jj < clique2.Count; jj++)
            {
                if (ii != jj)
                {
                    finder.Add((clique2[ii], clique2[jj]));
                }
            }   
        }
        
        StringBuilder log = new($"  {FormatClique(clique1)}\n+ {FormatClique(clique2)}\n");
        foreach (var clique in finder.FindAllMaximalCliques())
        {
            int distinct = clique.Select(e => e.idb).Distinct().Count();
            if (distinct > 1)
            {
                lock (addedNewElements)
                {
                    addedNewElements.Add(clique.ToList());    
                }
                log.Append($"= {FormatClique(clique)}\n");
            }
        }
        StaticMethods.VerboseLog.WriteHigh(IterationLog, log.ToString());
    }

    private List<List<Element>> GetChapterCliques(int chapter)
    {
        List<List<Element>> listOfCliques = [];
        List<Element> elements = [];
        for (int idx_idb = 0; idx_idb < this.bookIDBs.Count; idx_idb++)
        {
            int idb1 = this.bookIDBs[idx_idb];
            
            elements.AddRange(
                getChapterConstruct.GetChapter(idb1, chapter)
                    .ToLowerInvariant()
                    .Split(null)
                    .Where(e => e.Length > 0)
                    .Distinct()
                    .Select(e => new Element(e, idb1))
            ); 
        }
        
        if (elements.Count == 0)
            return [];

        
        var finder = new Algorithms.CliqueFinder<Element>();
        

        for (int i1 = 0; i1 < elements.Count; i1++)
        {
            for (int i2 = i1+1; i2 < elements.Count; i2++)
            {
                Element e1 = elements[i1];
                Element e2 = elements[i2];
                
                var similarity = CalculateSimilarity(e1, e2);

                if (similarity >= threshold)
                {
                    finder.Add((e1, e2));
                }

            }

            StepProgress(i1, elements.Count, "GetChapterCliques() | all chapters");
        }

        foreach (var clique in finder.FindAllMaximalCliques())
        {
            int distinct = clique.Select(e => e.idb).Distinct().Count();
            if (distinct > 1)
            {
                listOfCliques.Add(clique.ToList());
                StaticMethods.VerboseLog.WriteHigh($"initial-{chapter}", $"{FormatClique(clique)}\n");
            }
        }
        StaticMethods.VerboseLog.WriteHigh($"initial-{chapter}", $"cliques: {listOfCliques.Count}");

        return listOfCliques;
    }

    private decimal CalculateSimilarity(Element e1, Element e2)
    {
        Persistance.LanguageRules? ipaRule_idb1 = Array.Find(this.languageRulesWrapper.languageRules, element => element.IdbCompatible.Contains(e1.idb));
        ArgumentNullException.ThrowIfNull(ipaRule_idb1);
        Persistance.LanguageRules? ipaRule_idb2 = Array.Find(this.languageRulesWrapper.languageRules, element => element.IdbCompatible.Contains(e2.idb));
        ArgumentNullException.ThrowIfNull(ipaRule_idb2);

        var ipaText_idb1 = StaticMethods.IPA.ConvertToIpa(
            e1.text,
            ipaRule_idb1
        );

        var ipaText_idb2 = StaticMethods.IPA.ConvertToIpa(
            e2.text,
            ipaRule_idb2
        );

        var res = Algorithms.LevenshteinIPARandomChoiceAveragedWithCustomIpaDistance.Calculate(
            ipaText_idb1,
            ipaText_idb2,
            this.ipaLetterDistanceDict,
            this.randomIpaSize
        );    
        
        return 1 - (res.levensthein_distance / res.max_chapter_length);
    }

    private List<List<Element>> RemoveSubsets(List<List<Element>> lists)
    {
        var sets = lists
            .Select(l => (Original: l, Set: new HashSet<Element>(l)))
            .ToList();

        // index of a clique containing the given one, -1 when there is none
        int[] supersetOf = sets
            .Select(candidate => sets.FindIndex(other =>
                other.Set.Count > candidate.Set.Count &&
                candidate.Set.IsSubsetOf(other.Set)))
            .ToArray();

        StaticMethods.VerboseLog.WriteHigh(IterationLog, "=== REMOVED SUBSETS (removed clique -> clique which contains it) ===\n");

        List<List<Element>> kept = [];
        for (int i = 0; i < lists.Count; i++)
        {
            if (supersetOf[i] == -1)
            {
                kept.Add(lists[i]);
                continue;
            }

            // the superset could be removed as well, so follow it to the one which stays
            int superset = supersetOf[i];
            while (supersetOf[superset] != -1)
                superset = supersetOf[superset];

            StaticMethods.VerboseLog.WriteHigh(IterationLog, $"   {FormatClique(lists[i])}\n-> {FormatClique(lists[superset])}\n");
        }

        return kept;
    }

    private static void StepProgress(int i, int count, string label)
    {
        int step = (i + 1) * 100 / count - i * 100 / count;
        if (step > 0)
            StaticMethods.ConsoleProgress.PerformStep(step, label);
    }

    private static string FormatClique(List<Element> clique) =>
        $"[{string.Join(", ", clique.Select(e => $"({e.text}, {e.idb})"))}]";

    // Binary matrix for BEAST 2: one row per language, one column per clique (same order as in cliques.txt),
    // 1 = the language has a word in the clique.
    // Only cliques with at least 2 languages are kept, so a word of no language or of exactly one language can
    // never be observed. These N + 1 patterns go first, as ascertainment columns.
    private string FormatNexus(List<List<Element>> cliques)
    {
        List<int> idbs = this.bookIDBs.Distinct().ToList();
        Dictionary<int, string> taxa = GetTaxonNames(idbs);

        List<(string label, HashSet<int> idbs)> columns = [("asc_none", [])];
        columns.AddRange(idbs.Select(idb => ($"asc_only_{taxa[idb]}", new HashSet<int> { idb })));
        columns.AddRange(cliques.Select((clique, i) =>
            ($"c{i + 1}_{ToAsciiName(clique[0].text)}", clique.Select(e => e.idb).ToHashSet())
        ));

        int nameWidth = taxa.Values.Max(name => name.Length) + 2;
        string labels = string.Join(",\n", columns.Select((column, i) => $"        {i + 1} {column.label}"));
        string rows = string.Join("\n", idbs.Select(idb =>
            taxa[idb].PadRight(nameWidth) + string.Concat(columns.Select(column => column.idbs.Contains(idb) ? '1' : '0'))
        ));

        return $"""
            #NEXUS

            BEGIN DATA;
                DIMENSIONS NTAX={idbs.Count} NCHAR={columns.Count};
                FORMAT DATATYPE=STANDARD MISSING=? GAP=- SYMBOLS="01";
                CHARSTATELABELS
            {labels}
                ;
            MATRIX
            {rows}
            ;
            END;

            """;
    }

    private Dictionary<int, string> GetTaxonNames(List<int> idbs)
    {
        var names = idbs.ToDictionary(
            idb => idb,
            idb => this.mapIdbToName != null && this.mapIdbToName.TryGetValue(idb, out string? name)
                ? ToAsciiName(name)
                : $"idb_{idb}"
        );

        // taxon names have to be unique
        return names.ToDictionary(
            pair => pair.Key,
            pair => names.Values.Count(name => name == pair.Value) > 1 ? $"{pair.Value}_{pair.Key}" : pair.Value
        );
    }

    // NEXUS names can't have spaces, and diacritics are not safe in every program reading them
    private static string ToAsciiName(string text)
    {
        string decomposed = text.Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormKD);
        string withoutDiacritics = Regex.Replace(decomposed, @"\p{M}", "");
        return Regex.Replace(withoutDiacritics, "[^A-Za-z0-9]+", "_").Trim('_');
    }

    private void LogSummary(int newCliques, int mergedCount, int distinctCount, List<List<Element>> cliques)
    {
        int elements = cliques.Sum(clique => clique.Count);
        StaticMethods.VerboseLog.WriteNormal(
            "iterations-summary",
            $"{this.iteration,9} | {newCliques,11} | {mergedCount,19} | {distinctCount,25} | {cliques.Count,22} | {elements,8}"
        );
    }

    private class ListElementComparer : IEqualityComparer<List<Element>>
    {
        public bool Equals(List<Element>? x, List<Element>? y) =>
            x != null && y != null && x.Order().SequenceEqual(y.Order());

        public int GetHashCode(List<Element> obj) =>
            obj.Order().Aggregate(0, (hash, e) => HashCode.Combine(hash, e.GetHashCode()));

    }


}
