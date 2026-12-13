using System;
using System.Text;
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

    record Element(string text, int idb);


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
        uint supportiveMergeCount = 2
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
    }

    public void Start()
    {
        Console.WriteLine("Experiment!");
        StaticMethods.ConsoleProgress.Start();
        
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


        listOfCliques = listOfCliques.Distinct(new ListElementComparer()).ToList();
        listOfCliques = RemoveSubsets(listOfCliques);
        
        int preLen;
        int postLen;

        do
        {
            preLen = listOfCliques.Count;
            MergeChapterCliques(listOfCliques);

            listOfCliques = listOfCliques.Distinct(new ListElementComparer()).ToList();
            listOfCliques = RemoveSubsets(listOfCliques);
            postLen = listOfCliques.Count;
                
        } while (postLen != preLen);


        StringBuilder results = new();
        results.Append($"Len: {listOfCliques.Count}\n");
        foreach (var clique in listOfCliques.OrderByDescending(e => e.Count))
        {
            results.Append($"[{string.Join(", ", clique.Select(e => $"({e.text}, {e.idb})") )}]\n\n");
        }

        Console.WriteLine(results.ToString());

        StaticMethods.SaveTemporaryResults.Save(this.outputResultPath, new (string, string)[]
        {
            ("cliques.txt", results.ToString()),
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
            """)
        });
    }
    
    private void MergeChapterCliques(List<List<Element>> listOfCliques)
    {
        bool[] used = new bool[listOfCliques.Count];
        object usedLocker = new object();
        List<List<Element>> addedNewElements = [];
        object addLocker = new object();
        StaticMethods.ConsoleProgress.Start();

        Parallel.ForEach(
            Enumerable.Range(0, listOfCliques.Count),
            new ParallelOptions { MaxDegreeOfParallelism = (int)this.parallelWorkers },
            i => MergeWithSimilarClique(i, listOfCliques, used, usedLocker, addedNewElements)
        );

        listOfCliques.AddRange(addedNewElements);
    }

    private void MergeWithSimilarClique(
        int i,
        List<List<Element>> listOfCliques,
        bool[] used,
        object usedLocker,
        List<List<Element>> addedNewElements
    )
    {
        if (i % 100 == 0)
            StaticMethods.ConsoleProgress.Write(i, listOfCliques.Count, "MergeChapterCliques()");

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

        foreach (Element c1 in clique1)
        {
            foreach (Element c2 in clique2)
            {
                if (c1 == c2)
                    continue;

                var sim = CalculateSimilarity(c1, c2);
                if (sim >= threshold)
                {
                    finder.Add((c1, c2));
                }
            }
        }

        return finder.GetGraphCount() > 0;
    }

    private static void AddMergedCliques(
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
        
        foreach (var clique in finder.FindAllMaximalCliques())
        {
            int distinct = clique.Select(e => e.idb).Distinct().Count();
            if (distinct > 1)
            {
                lock (addedNewElements)
                {
                    addedNewElements.Add(clique.ToList());    
                }
            }
        }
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
            if (i1 % 100 == 0)
                StaticMethods.ConsoleProgress.Write(i1, elements.Count, $"GetChapterCliques() | chapter: {chapter}");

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
        }

        foreach (var clique in finder.FindAllMaximalCliques())
        {
            int distinct = clique.Select(e => e.idb).Distinct().Count();
            if (distinct > 1)
            {
                listOfCliques.Add(clique.ToList());
            }
        }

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

    private static List<List<Element>> RemoveSubsets(List<List<Element>> lists)
    {
        var sets = lists
            .Select(l => (Original: l, Set: new HashSet<Element>(l)))
            .ToList();

        return sets
            .Where(candidate => !sets.Any(other =>
                other.Set.Count > candidate.Set.Count &&
                candidate.Set.IsSubsetOf(other.Set)))
            .Select(x => x.Original)
            .ToList();
    }

    private class ListElementComparer : IEqualityComparer<List<Element>>
    {
        public bool Equals(List<Element>? x, List<Element>? y) =>
            x != null && y != null &&
            x.OrderBy(e => e.idb).ThenBy(agent => agent.text).SequenceEqual(
                y.OrderBy(e => e.idb).ThenBy(agent => agent.text)
            );

        public int GetHashCode(List<Element> obj) =>
            obj.OrderBy(e => e.idb).ThenBy(agent => agent.text)
            .Aggregate(0, (hash, e) => HashCode.Combine(hash, e.GetHashCode()));

    }


}
