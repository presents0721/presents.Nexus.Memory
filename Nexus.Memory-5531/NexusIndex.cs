using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Nexus.Memory;

public sealed class IndexHit
{
    public string RecordId { get; set; } = "";
    public string Title { get; set; } = "";
    public int Level { get; set; }
    public string Kind { get; set; } = "";
    public DateTime Time { get; set; }
    public bool Archived { get; set; }
    public double Score { get; set; }
    public double Bm25 { get; set; }
    public double EntityScore { get; set; }
    public double GraphScore { get; set; }
    public double VectorScore { get; set; }
    public double RecencyScore { get; set; }
    /// <summary>情绪/需求「形状」吻合分</summary>
    public double ShapeScore { get; set; }
    /// <summary>处境（故障/钱/想不出/情绪外露…）吻合分</summary>
    public double SituationScore { get; set; }
    /// <summary>标题/二字词命中分</summary>
    public double TitleScore { get; set; }
    /// <summary>时间窗命中</summary>
    public double TimeScore { get; set; }
    /// <summary>情绪亲和命中</summary>
    public double MoodScore { get; set; }
    public string Text { get; set; } = "";
    public string Snippet { get; set; } = "";
    public int Chars { get; set; }
}

public sealed class IndexSearchResult
{
    public List<string> Entities { get; set; } = new();
    public List<IndexHit> Candidates { get; set; } = new();
    public List<IndexHit> Selected { get; set; } = new();
    public int LexicalCount { get; set; }
    public int EntityMatched { get; set; }
    public int GraphExpanded { get; set; }
    public int VectorMatched { get; set; }
    public bool VectorUsed { get; set; }
    public List<string> QueryTokens { get; set; } = new();
}

public sealed class SearchOptions
{
    public int TopK { get; set; } = 4;
    public double MinScore { get; set; } = 0.18;
    public int SkipRecentDays { get; set; }
    public int HalfLifeDays { get; set; } = 45;
    public double VectorWeight { get; set; } = 0.35;
    public float[]? QueryVector { get; set; }
    public Dictionary<string, float[]>? Vectors { get; set; }
    public List<NexusGraphNode>? GraphNodes { get; set; }
    public List<NexusGraphEdge>? GraphEdges { get; set; }
    public bool IncludeFacts { get; set; } = true;
    public bool IncludeTurns { get; set; } = true;
    /// <summary>空=全部；main=主池；group:123=群池；shared 条目两边可见</summary>
    public string Scope { get; set; } = "";
    /// <summary>冷召回不按时间衰减：明确线索找回多年前的旧事时，年龄不该压过相关性</summary>
    public bool IgnoreRecency { get; set; }
    /// <summary>线索里解析出的时间窗；只做软加成，不做硬过滤</summary>
    public DateTime? TimeStart { get; set; }
    public DateTime? TimeEnd { get; set; }
    /// <summary>当前情绪标签与亲和权重（0 = 关闭）</summary>
    public string CurrentMood { get; set; } = "";
    public double MoodWeight { get; set; }
    /// <summary>RRF 排名共识加成（0 = 关闭）</summary>
    public bool UseRrf { get; set; }
    public double RrfWeight { get; set; }
    /// <summary>形状/处境重排 + 空手门槛；关掉退回纯字面检索</summary>
    public bool ShapeRecall { get; set; } = true;
}

/// <summary>
/// 本地 BM25 索引 + 实体/图谱扩展 + MMR 多样性重排。
/// 每次 Build 都是纯内存计算，几十毫秒级，不调用任何模型。
/// </summary>
public sealed class NexusIndex
{
    sealed class Chunk
    {
        public string RecordId = "";
        public string Title = "";
        public string Text = "";
        public string Kind = "";
        public int Level;
        public DateTime Time;
        /// <summary>召回保鲜时间：被再次想起时推到当下，只影响新近度，不改日期语义</summary>
        public DateTime FreshTime;
        public bool Archived;
        public bool Pinned;
        public double Weight = 1;
        public int AccessCount;
        public string Scope = NexusChannel.MainScope;
        public string Mood = "";
        public Dictionary<string, int> Tf = new(StringComparer.Ordinal);
        public int Length;
        public HashSet<string> Entities = new(StringComparer.Ordinal);
        /// <summary>返回时的「形状」：情绪低/高/卡 + 需求要人靠近/要结论/要做事</summary>
        public string ShapeEmotion = "";
        public string ShapeNeed = "";
        /// <summary>这段话命中的处境（作息/故障/钱/想不出/情绪外露…）</summary>
        public HashSet<string> Situations = new(StringComparer.Ordinal);
    }

    readonly List<Chunk> chunks = new();
    readonly Dictionary<string, List<int>> postings = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> docFreq = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> shapeEmotionFreq = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> shapeNeedFreq = new(StringComparer.Ordinal);
    // 增量缓存：正文没变的记录/原文轮次直接复用已分词的 Chunk，避免每次全量重算
    readonly Dictionary<string, CachedChunks> recordCache = new(StringComparer.Ordinal);
    readonly Dictionary<string, CachedChunks> turnCache = new(StringComparer.Ordinal);

    sealed class CachedChunks
    {
        public string Signature = "";
        public List<Chunk> Chunks = new();
    }
    double averageLength = 1;
    readonly Random random = new(20261028);

    public int Count => chunks.Count;
    public int RecordChunkCount { get; private set; }
    public int FactChunkCount { get; private set; }
    public int TurnChunkCount { get; private set; }

    /// <summary>召回保鲜：把命中记录的索引新近度推到当下。只动 FreshTime，不改记录日期，也不影响时间窗过滤。</summary>
    public void Touch(IEnumerable<string> recordIds, DateTime at)
    {
        var ids = new HashSet<string>(recordIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0) return;
        foreach (Chunk chunk in chunks)
        {
            if (!ids.Contains(chunk.RecordId)) continue;
            if (at > chunk.FreshTime) chunk.FreshTime = at;
        }
    }

    /// <summary>
    /// 分层半衰期：L5 心核与常驻不衰减；L4 铭刻 4 倍基准（默认 180 天）；
    /// L2/L3 为 4/3 倍基准（默认 60 天）；L1 萃取约 0.47 倍基准（默认 21 天）；矿脉沿用基准。
    /// </summary>
    static double HalfLifeOf(Chunk c, double baseDays)
    {
        if (c.Pinned || c.Level >= 5) return 0;
        if (c.Kind == "fact") return baseDays;
        if (c.Kind == "turn") return Math.Max(1, baseDays * 0.47);
        return c.Level switch
        {
            >= 4 => baseDays * 4.0,
            >= 2 => baseDays * 4.0 / 3.0,
            _ => Math.Max(1, baseDays * 0.47)
        };
    }

    public void Build(
        IEnumerable<NexusRecord> records,
        IEnumerable<NexusFact> facts,
        IEnumerable<NexusTurn> turns,
        int recentTurnDays = 30,
        int maxTurnChunks = 4000,
        int factStaleDays = 0)
    {
        chunks.Clear();
        postings.Clear();
        docFreq.Clear();
        RecordChunkCount = FactChunkCount = TurnChunkCount = 0;
        var seenRecords = new HashSet<string>(StringComparer.Ordinal);

        foreach (NexusRecord record in records)
        {
            seenRecords.Add(record.Id);
            AddRecordChunks(record);
        }
        foreach (NexusFact fact in facts)
        {
            if (fact.Status is "archived" or "superseded" or "conflict") continue;
            string text = $"{fact.Subject} {fact.Attribute} {fact.Value}";
            bool stale = factStaleDays > 0 && NexusFact.IsStale(fact, factStaleDays);
            DateTime seenAt = fact.ConfirmedAt != default ? fact.ConfirmedAt
                : fact.UpdatedAt == default ? fact.CreatedAt : fact.UpdatedAt;
            AddChunk(new Chunk
            {
                RecordId = fact.Id,
                Title = $"{fact.Subject} · {fact.Attribute}",
                Text = text,
                Kind = "fact",
                Level = 0,
                Time = seenAt,
                Weight = fact.Pinned ? 2.0 : stale ? 0.8 : 1.0,
                Archived = fact.Status is "superseded" or "conflict",
                Scope = string.IsNullOrWhiteSpace(fact.Scope) ? NexusChannel.MainScope : fact.Scope,
                Entities = new HashSet<string>(StringComparer.Ordinal) { fact.Subject }
            });
            FactChunkCount++;
        }

        DateTime cutoff = DateTime.Now.AddDays(-Math.Max(1, recentTurnDays));
        int addedTurns = 0;
        var seenTurns = new HashSet<string>(StringComparer.Ordinal);
        foreach (NexusTurn turn in turns.Reverse())
        {
            if (turn.Ts < cutoff) continue;
            string body = NexusText.StripMeta(turn.Content);
            if (body.Length < 8) continue;
            seenTurns.Add(turn.Id);
            string signature = turn.Id + "|" + turn.Role + "|" + turn.Content.GetHashCode() + "|" + turn.Scope;
            CachedChunks? cached = turnCache.TryGetValue(turn.Id, out CachedChunks? hit) ? hit : null;
            if (cached != null && cached.Signature == signature)
            {
                chunks.AddRange(cached.Chunks);
                TurnChunkCount += cached.Chunks.Count;
            }
            else
            {
                var built = new List<Chunk>();
                var parts = SplitText(body, 300);
                foreach (string part in parts)
                {
                    Chunk? chunk = Prepare(new Chunk
                    {
                        RecordId = turn.Id,
                        Title = turn.Role.Contains("user", StringComparison.OrdinalIgnoreCase) ? "原文·用户" : "原文·角色",
                        Text = part,
                        Kind = "turn",
                        Level = 0,
                        Time = turn.Ts,
                        Weight = 0.8,
                        Scope = string.IsNullOrWhiteSpace(turn.Scope) ? NexusChannel.MainScope : turn.Scope,
                        Entities = new HashSet<string>(NexusText.ExtractEntities(part), StringComparer.Ordinal)
                    });
                    if (chunk == null) continue;
                    built.Add(chunk);
                    TurnChunkCount++;
                }
                turnCache[turn.Id] = new CachedChunks { Signature = signature, Chunks = built };
                chunks.AddRange(built);
            }
            addedTurns++;
            if (addedTurns >= maxTurnChunks) break;
        }
        if (turnCache.Count > 6000)
        {
            foreach (string key in turnCache.Keys.Where(k => !seenTurns.Contains(k)).Take(turnCache.Count - 5000).ToList())
                turnCache.Remove(key);
        }
        foreach (string key in recordCache.Keys.Where(k => !seenRecords.Contains(k)).ToList())
            recordCache.Remove(key);

        RebuildPostings();
    }

    void AddRecordChunks(NexusRecord record)
    {
        string title = string.IsNullOrWhiteSpace(record.Title) ? record.KindText : record.Title;
        HashSet<string> entities = new(record.Entities, StringComparer.OrdinalIgnoreCase);
        if (entities.Count == 0)
            entities = new HashSet<string>(NexusText.ExtractEntities(record.Summary), StringComparer.OrdinalIgnoreCase);

        string signature = record.Id + "|" + record.Level + "|" + record.Kind + "|" + title
                           + "|" + record.Summary.GetHashCode() + "|" + string.Join(",", entities)
                           + "|" + record.Scope;
        CachedChunks? cached = recordCache.TryGetValue(record.Id, out CachedChunks? hit) ? hit : null;
        if (cached != null && cached.Signature == signature)
        {
            DateTime time = record.EndTime == default ? record.CreatedAt : record.EndTime;
            DateTime fresh = record.LastAccess > time ? record.LastAccess : time;
            foreach (Chunk chunk in cached.Chunks)
            {
                chunk.Time = time;
                chunk.FreshTime = fresh;
                chunk.Archived = record.Archived;
                chunk.Pinned = record.Pinned;
                chunk.Weight = record.Weight;
                chunk.AccessCount = record.AccessCount;
                chunk.Mood = record.Mood ?? "";
            }
            chunks.AddRange(cached.Chunks);
            RecordChunkCount++;
            return;
        }

        var built = new List<Chunk>();
        var parts = SplitText(record.Summary, 280).ToList();
        if (parts.Count == 0) parts.Add(title);
        DateTime recordTime = record.EndTime == default ? record.CreatedAt : record.EndTime;
        DateTime recordFresh = record.LastAccess > recordTime ? record.LastAccess : recordTime;
        foreach (string part in parts)
        {
            Chunk? chunk = Prepare(new Chunk
            {
                RecordId = record.Id,
                Title = title,
                Text = $"{title}\n{part}",
                Kind = record.Kind,
                Level = record.Level,
                Time = recordTime,
                FreshTime = recordFresh,
                Archived = record.Archived,
                Pinned = record.Pinned,
                Weight = record.Weight,
                AccessCount = record.AccessCount,
                Scope = string.IsNullOrWhiteSpace(record.Scope) ? NexusChannel.MainScope : record.Scope,
                Mood = record.Mood ?? "",
                Entities = entities
            });
            if (chunk != null) built.Add(chunk);
        }
        recordCache[record.Id] = new CachedChunks { Signature = signature, Chunks = built };
        chunks.AddRange(built);
        RecordChunkCount++;
    }

    Chunk? Prepare(Chunk chunk)
    {
        chunk.Text = NexusText.Normalize(chunk.Text);
        if (chunk.Text.Length == 0) return null;
        if (chunk.FreshTime == default) chunk.FreshTime = chunk.Time;
        foreach (string token in NexusText.Tokenize(chunk.Text))
        {
            chunk.Tf.TryGetValue(token, out int n);
            chunk.Tf[token] = n + 1;
            chunk.Length++;
        }
        (chunk.ShapeEmotion, chunk.ShapeNeed) = NexusRecallShape.Parse(chunk.Text + " " + chunk.Title);
        chunk.Situations = NexusRecallShape.SituationsOf(chunk.Text + " " + chunk.Title);
        return chunk.Length == 0 ? null : chunk;
    }

    void AddChunk(Chunk chunk)
    {
        Chunk? ready = Prepare(chunk);
        if (ready != null) chunks.Add(ready);
    }

    static IEnumerable<string> SplitText(string text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        var current = new StringBuilder();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (current.Length > 0 && current.Length + line.Length + 1 > maxChars)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (line.Length > maxChars)
            {
                foreach (string piece in HardSplit(line, maxChars))
                {
                    if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                    yield return piece;
                }
                continue;
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    static IEnumerable<string> HardSplit(string text, int maxChars)
    {
        for (int i = 0; i < text.Length; i += maxChars)
            yield return text.Substring(i, Math.Min(maxChars, text.Length - i));
    }

    static double FacetRank(string? kind) => (kind ?? "").ToLowerInvariant() switch
    {
        "self" or "person" or "group" => 0.85,
        "place" => 0.80,
        "work" or "tech" => 0.62,
        "event" => 0.58,
        _ => 0.50
    };

    void RebuildPostings()
    {
        long total = 0;
        shapeEmotionFreq.Clear();
        shapeNeedFreq.Clear();
        for (int i = 0; i < chunks.Count; i++)
        {
            Chunk c = chunks[i];
            total += c.Length;
            foreach (string token in c.Tf.Keys)
            {
                if (!postings.TryGetValue(token, out List<int>? list))
                {
                    list = new List<int>();
                    postings[token] = list;
                }
                list.Add(i);
            }
            if (c.ShapeEmotion.Length > 0)
                shapeEmotionFreq[c.ShapeEmotion] = (shapeEmotionFreq.TryGetValue(c.ShapeEmotion, out int e) ? e : 0) + 1;
            if (c.ShapeNeed.Length > 0)
                shapeNeedFreq[c.ShapeNeed] = (shapeNeedFreq.TryGetValue(c.ShapeNeed, out int n) ? n : 0) + 1;
        }
        foreach (var pair in postings) docFreq[pair.Key] = pair.Value.Count;
        averageLength = chunks.Count == 0 ? 1 : Math.Max(1, (double)total / chunks.Count);
    }

    public IndexSearchResult Search(string query, SearchOptions options)
    {
        var result = new IndexSearchResult { VectorUsed = options.VectorWeight > 0 && options.QueryVector != null && options.Vectors != null };
        if (chunks.Count == 0 || string.IsNullOrWhiteSpace(query))
            return result;

        List<string> queryTokens = NexusText.Tokenize(query);
        result.QueryTokens = queryTokens.Take(24).ToList();
        if (queryTokens.Count == 0) return result;

        var scores = new Dictionary<int, double>();
        int n = chunks.Count;
        var recordChunks = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < chunks.Count; i++)
        {
            string rid = chunks[i].RecordId;
            if (!recordChunks.TryGetValue(rid, out List<int>? list))
            {
                list = new List<int>();
                recordChunks[rid] = list;
            }
            list.Add(i);
        }
        int queryDistinct = queryTokens.Distinct(StringComparer.Ordinal).Count();
        (string qEmotion, string qNeed) = options.ShapeRecall ? NexusRecallShape.Parse(query) : ("", "");
        HashSet<string> qSituations = options.ShapeRecall ? NexusRecallShape.SituationsOf(query) : new HashSet<string>(StringComparer.Ordinal);
        List<string> titleBigrams = options.ShapeRecall ? NexusRecallShape.TitleBigrams(query) : new List<string>();
        double k1 = 1.2, b = 0.75;
        foreach (string token in queryTokens.Distinct(StringComparer.Ordinal))
        {
            if (!postings.TryGetValue(token, out List<int>? list)) continue;
            int df = docFreq.TryGetValue(token, out int d) ? d : list.Count;
            double idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
            foreach (int index in list)
            {
                Chunk c = chunks[index];
                c.Tf.TryGetValue(token, out int tf);
                double denom = tf + k1 * (1 - b + b * c.Length / averageLength);
                double gain = idf * (tf * (k1 + 1)) / Math.Max(0.0001, denom);
                scores.TryGetValue(index, out double old);
                scores[index] = old + gain;
            }
        }
        result.LexicalCount = scores.Count;

        // 实体
        var queryEntities = new HashSet<string>(NexusText.ExtractEntities(query), StringComparer.OrdinalIgnoreCase);
        if (options.GraphNodes != null)
        {
            foreach (NexusGraphNode node in options.GraphNodes)
            {
                if (node.Name.Length >= 2 && query.Contains(node.Name, StringComparison.OrdinalIgnoreCase))
                    queryEntities.Add(node.Name);
            }
        }
        result.Entities = queryEntities.Take(12).ToList();

        var entityHits = new Dictionary<int, double>();
        if (queryEntities.Count > 0)
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                Chunk c = chunks[i];
                int matched = 0;
                foreach (string entity in queryEntities)
                    if (c.Entities.Contains(entity) || c.Text.Contains(entity, StringComparison.OrdinalIgnoreCase))
                        matched++;
                if (matched > 0)
                {
                    entityHits[i] = Math.Min(1.0, (double)matched / queryEntities.Count);
                    result.EntityMatched++;
                }
            }
        }

        // 图谱多入口：直接命中节点（人物/地点/主题） + 邻域扩展
        var graphHits = new Dictionary<int, double>();
        if (options.GraphNodes != null && options.GraphEdges != null && queryEntities.Count > 0)
        {
            var nodeByName = options.GraphNodes.ToDictionary(x => x.Name, x => x, StringComparer.OrdinalIgnoreCase);
            foreach (string entity in queryEntities)
            {
                if (!nodeByName.TryGetValue(entity, out NexusGraphNode? node)) continue;
                double rank = FacetRank(node.Kind);
                foreach (string rid in node.RecordIds)
                {
                    if (!recordChunks.TryGetValue(rid, out List<int>? list)) continue;
                    foreach (int index in list)
                    {
                        graphHits[index] = Math.Max(graphHits.TryGetValue(index, out double old) ? old : 0, rank);
                        result.GraphExpanded++;
                    }
                }
            }
            var neighborNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NexusGraphEdge edge in options.GraphEdges)
            {
                bool hasA = queryEntities.Contains(edge.A);
                bool hasB = queryEntities.Contains(edge.B);
                if (hasA == hasB) continue;
                neighborNames.Add(hasA ? edge.B : edge.A);
                if (hasB) neighborNames.Add(edge.A);
            }
            foreach (string neighbor in neighborNames.Where(x => !queryEntities.Contains(x)).Take(48))
            {
                if (!nodeByName.TryGetValue(neighbor, out NexusGraphNode? node)) continue;
                foreach (string rid in node.RecordIds)
                {
                    if (!recordChunks.TryGetValue(rid, out List<int>? list)) continue;
                    foreach (int index in list)
                    {
                        graphHits[index] = Math.Max(graphHits.TryGetValue(index, out double old) ? old : 0, 0.55);
                        result.GraphExpanded++;
                    }
                }
            }
        }

        // 向量（可选）
        var vectorHits = new Dictionary<int, double>();
        if (result.VectorUsed)
        {
            float[] q = options.QueryVector!;
            Dictionary<string, float[]> vectors = options.Vectors!;
            foreach ((string key, float[] vec) in vectors)
            {
                double sim = Cosine(q, vec);
                if (sim <= 0.2) continue;
                if (!recordChunks.TryGetValue(key, out List<int>? list)) continue;
                foreach (int i in list)
                    vectorHits[i] = Math.Max(vectorHits.TryGetValue(i, out double old) ? old : 0, sim);
            }
            result.VectorMatched = vectorHits.Count;
        }

        // RRF：各路排名共识加成（不需要分数归一化，跨检索腿更稳）
        var rrf = new Dictionary<int, double>();
        double maxRrf = 1;
        if (options.UseRrf && options.RrfWeight > 0)
        {
            void AddLeg(IEnumerable<int> ordered)
            {
                int rank = 1;
                foreach (int i in ordered.Take(200))
                {
                    rrf[i] = (rrf.TryGetValue(i, out double s) ? s : 0) + 1.0 / (60 + rank);
                    rank++;
                }
            }
            AddLeg(scores.OrderByDescending(k => k.Value).Select(k => k.Key));
            AddLeg(entityHits.OrderByDescending(k => k.Value).Select(k => k.Key));
            AddLeg(graphHits.OrderByDescending(k => k.Value).Select(k => k.Key));
            AddLeg(vectorHits.OrderByDescending(k => k.Value).Select(k => k.Key));
            foreach (double value in rrf.Values) maxRrf = Math.Max(maxRrf, value);
        }

        var union = new HashSet<int>(scores.Keys);
        foreach (int i in entityHits.Keys) union.Add(i);
        foreach (int i in graphHits.Keys) union.Add(i);
        foreach (int i in vectorHits.Keys) union.Add(i);
        if (union.Count == 0) return result;

        double maxBm25 = scores.Count == 0 ? 1 : Math.Max(1e-9, scores.Values.Max());
        double baseHalfLife = Math.Max(1, options.HalfLifeDays);
        var candidates = new List<IndexHit>();
        foreach (int index in union)
        {
            Chunk c = chunks[index];
            if (!NexusChannel.Allows(c.Scope, options.Scope)) continue;
            scores.TryGetValue(index, out double bm25Raw);
            entityHits.TryGetValue(index, out double entity);
            graphHits.TryGetValue(index, out double graph);
            vectorHits.TryGetValue(index, out double vector);
            double halfLife = HalfLifeOf(c, baseHalfLife);
            double recency = options.IgnoreRecency
                ? 1.0
                : halfLife <= 0
                    ? 1.0
                    : Math.Exp(-Math.Max(0, (DateTime.Now - c.FreshTime).TotalDays) / halfLife);
            double timeBoost = 0;
            if (options.TimeStart.HasValue || options.TimeEnd.HasValue)
            {
                DateTime start = options.TimeStart ?? DateTime.MinValue;
                DateTime end = options.TimeEnd ?? DateTime.MaxValue;
                if (c.Time >= start && c.Time < end) timeBoost = 0.12;
            }
            double moodBoost = 0;
            if (options.MoodWeight > 0 && c.Mood.Length > 0)
            {
                double current = NexusMood.Polarity(options.CurrentMood);
                double past = NexusMood.Polarity(c.Mood);
                if (current != 0 && past == current)
                    moodBoost = Math.Max(0, Math.Min(0.15, options.MoodWeight));
            }
            double rrfBoost = 0;
            if (options.UseRrf && options.RrfWeight > 0 && rrf.TryGetValue(index, out double rrfRaw))
                rrfBoost = rrfRaw / maxRrf * Math.Clamp(options.RrfWeight, 0, 0.3);
            double weight = Math.Max(0.2, Math.Min(3, c.Weight + c.AccessCount * 0.02));
            double lexical = bm25Raw / maxBm25;
            if (c.Pinned) lexical = Math.Min(1, lexical + 0.08);

            // 标题命中：记忆标题往往就是一句话摘要，值得单独加权
            List<string> titleTokens = NexusText.Tokenize(c.Title);
            int titleHit = 0;
            if (titleTokens.Count > 0)
            {
                var querySet = new HashSet<string>(queryTokens, StringComparer.Ordinal);
                foreach (string token in titleTokens)
                    if (querySet.Contains(token)) titleHit++;
            }
            double titleScore = queryDistinct == 0 ? 0 : Math.Min(1.0, (double)titleHit / queryDistinct);
            if (!string.IsNullOrWhiteSpace(query) && c.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                titleScore = 1.0;
            if (titleBigrams.Count > 0)
            {
                int bigramHits = 0;
                foreach (string bigram in titleBigrams)
                    if (c.Title.Contains(bigram, StringComparison.OrdinalIgnoreCase)) bigramHits++;
                titleScore = Math.Max(titleScore, Math.Min(1.0, bigramHits / 3.0));
            }

            // 形状（情绪/需求）吻合：同状态的事更值得回想；常见形状按稀有度打折
            double shapeBoost = 0;
            int shapeHits = 0;
            if (qEmotion.Length > 0 && c.ShapeEmotion.Length > 0 && c.ShapeEmotion == qEmotion)
            {
                shapeHits++;
                shapeBoost += 0.34 / Math.Sqrt(1 + (shapeEmotionFreq.TryGetValue(qEmotion, out int fe) ? fe : 1));
            }
            if (qNeed.Length > 0 && c.ShapeNeed.Length > 0 && c.ShapeNeed == qNeed)
            {
                shapeHits++;
                shapeBoost += 0.34 / Math.Sqrt(1 + (shapeNeedFreq.TryGetValue(qNeed, out int fn) ? fn : 1));
            }
            if (shapeHits == 2) shapeBoost += 0.1;

            // 处境层：故障/钱/想不出/情绪外露这类场景，只做附加分，不能单独把人领进来
            double situationBoost = 0;
            int situationHits = 0;
            foreach (string tag in qSituations)
            {
                if (!c.Situations.Contains(tag)) continue;
                situationHits++;
                situationBoost += NexusRecallShape.SituationWeight(tag);
            }
            situationBoost = Math.Min(0.45, situationBoost) * 0.4;

            // 空手门槛：只有权重/时间衰减撑起来的候选一律不要，宁可返回空
            bool hasEvidence = lexical >= 0.15 || entity > 0 || graph > 0 || titleScore >= 0.25
                               || timeBoost > 0 || shapeHits >= 2 || situationHits >= 2;
            if (options.ShapeRecall && !hasEvidence) continue;

            double vectorWeight = result.VectorUsed ? Math.Max(0, Math.Min(0.8, options.VectorWeight)) : 0;
            double rest = 1 - vectorWeight;
            double score = (lexical * 0.42 + entity * 0.18 + graph * 0.13 + titleScore * 0.19
                            + recency * 0.05 + weight * 0.03 + timeBoost + moodBoost + rrfBoost
                            + shapeBoost * 0.55 + situationBoost) * rest
                           + vector * vectorWeight;
            if (c.Kind == "fact") score += 0.03;
            if (score < options.MinScore) continue;
            if (c.Kind == "turn" && !options.IncludeTurns) continue;
            if (c.Kind == "fact" && !options.IncludeFacts) continue;
            if (options.SkipRecentDays > 0 && c.Kind != "fact"
                && c.Time > DateTime.Now.AddDays(-options.SkipRecentDays) && !c.Pinned)
                continue;

            var hit = new IndexHit
            {
                RecordId = c.RecordId,
                Title = c.Title,
                Level = c.Level,
                Kind = c.Kind,
                Time = c.Time,
                Archived = c.Archived,
                Score = score,
                Bm25 = lexical,
                EntityScore = entity,
                GraphScore = graph,
                VectorScore = vector,
                RecencyScore = recency,
                ShapeScore = shapeBoost,
                SituationScore = situationBoost,
                TitleScore = titleScore,
                TimeScore = timeBoost,
                MoodScore = moodBoost,
                Text = c.Text,
                Chars = c.Text.Length,
                Snippet = BuildSnippet(c.Text, c.Title, query)
            };
            candidates.Add(hit);
        }

        candidates = candidates.OrderByDescending(x => x.Score).Take(80).ToList();
        result.Candidates = candidates.Take(30).ToList();

        // 每个 RecordId 只留最佳片段
        var bestPerRecord = new Dictionary<string, IndexHit>(StringComparer.Ordinal);
        foreach (IndexHit hit in candidates)
        {
            if (!bestPerRecord.TryGetValue(hit.RecordId, out IndexHit? old) || hit.Score > old.Score)
                bestPerRecord[hit.RecordId] = hit;
        }
        var deduped = bestPerRecord.Values.OrderByDescending(x => x.Score).ToList();

        // MMR：既相关又多样
        var selected = new List<IndexHit>();
        var pool = new List<IndexHit>(deduped);
        while (pool.Count > 0 && selected.Count < Math.Max(1, options.TopK))
        {
            IndexHit? pick = null;
            double best = double.MinValue;
            foreach (IndexHit candidate in pool)
            {
                double maxSim = 0;
                foreach (IndexHit chosen in selected)
                    maxSim = Math.Max(maxSim, NexusText.Similarity(candidate.Text, chosen.Text));
                double mmr = candidate.Score * 0.72 - maxSim * 0.28;
                if (mmr > best)
                {
                    best = mmr;
                    pick = candidate;
                }
            }
            if (pick == null) break;
            selected.Add(pick);
            pool.Remove(pick);
        }
        result.Selected = selected;
        return result;
    }

    static string BuildSnippet(string text, string title, string query)
    {
        string snippet = NexusText.Snippet(text, query, 110);
        if (snippet.StartsWith(title, StringComparison.Ordinal))
        {
            string rest = text.StartsWith(title, StringComparison.Ordinal) ? text[title.Length..].Trim() : text;
            if (rest.Length >= 4)
            {
                string better = NexusText.Snippet(rest, query, 110);
                if (better.Length >= 4) snippet = better;
            }
        }
        return snippet;
    }

    static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        if (na < 1e-9 || nb < 1e-9) return 0;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}

/// <summary>
/// 回忆的「形状」与「处境」：不靠语义模型，只靠少量正则给检索补一层人情味。
/// 形状 = 此刻的情绪（低/高/卡）+ 需求（要人靠近/要结论/要做事）；处境 = 这句话所在的场景。
/// </summary>
public static class NexusRecallShape
{
    sealed class Rule
    {
        public string Tag = "";
        public double Weight = 1;
        public System.Text.RegularExpressions.Regex Pattern = null!;
    }

    static Rule R(string tag, double weight, string pattern) => new()
    {
        Tag = tag,
        Weight = weight,
        Pattern = new System.Text.RegularExpressions.Regex(pattern,
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    };

    static readonly Rule[] EmotionRules =
    {
        R("低", 1, @"难受|烦|累|撑|崩|失望|怕|生气|委屈|不想|恋旧|撑不住|难过|焦虑|失眠|孤独"),
        R("高", 1, @"通了|成功|好使|搞定|做成|对了|成了|装上|开心|高兴|顺利"),
        R("卡", 1, @"不懂|卡住|卡了|为什么|没懂|搞不清|不明白|想不通|怎么办|拿不准")
    };

    static readonly Rule[] NeedRules =
    {
        R("要人靠近", 1, @"孤独|一个人|陪我|找我|说话|夜里|凌晨|睡|聊天|撑不住|难受"),
        R("要结论", 1, @"为什么|到底|是不是|对不对|能不能|该不该|哪个对|有没有"),
        R("要做事", 1, @"改|修|装|做|写|删|标|补|跑|弄")
    };

    static readonly Rule[] SituationRules =
    {
        R("作息", 0.45, @"熬夜|早起|失眠|好困|几点|凌晨|睡不着"),
        R("会话", 0.45, @"会话|上下文|窗口|重开|压缩|记得住|忘记|记忆"),
        R("故障", 0.50, @"崩|报错|起不来|白屏|装不上|不生效|打不开|失败"),
        R("钱", 0.50, @"钱|元|花|账单|token|流量|费用"),
        R("想不出", 0.30, @"不知道|想不出|没想好|怎么办|拿不准|纠结"),
        R("情绪外露", 0.50, @"撑不住|难受|烦躁|好累|难过|不想动|空虚|委屈|崩溃"),
        R("诗", 0.45, @"诗|韵|这句|写得|文案"),
        R("看到的", 0.30, @"照片|月亮|天空|天气|图片|看到|刷到|视频")
    };

    static readonly HashSet<string> TitleStop = new(StringComparer.Ordinal)
    {
        "怎么", "什么", "为什", "这个", "那个", "我们", "他们", "是不", "不是", "么办",
        "了吗", "的时", "时候", "一个", "可以", "就是", "今天", "昨天", "明天", "现在", "一下", "帮我"
    };

    public static (string Emotion, string Need) Parse(string? text)
    {
        string value = text ?? "";
        string emotion = "";
        string need = "";
        foreach (Rule rule in EmotionRules)
        {
            if (!rule.Pattern.IsMatch(value)) continue;
            emotion = rule.Tag;
            break;
        }
        foreach (Rule rule in NeedRules)
        {
            if (!rule.Pattern.IsMatch(value)) continue;
            need = rule.Tag;
            break;
        }
        return (emotion, need);
    }

    public static HashSet<string> SituationsOf(string? text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        string value = text ?? "";
        if (value.Length == 0) return set;
        foreach (Rule rule in SituationRules)
            if (rule.Pattern.IsMatch(value)) set.Add(rule.Tag);
        return set;
    }

    public static double SituationWeight(string tag)
    {
        foreach (Rule rule in SituationRules)
            if (string.Equals(rule.Tag, tag, StringComparison.Ordinal)) return rule.Weight;
        return 0.3;
    }

    /// <summary>把问句切成二字词，用来和标题对一对；这是元素表覆盖不到时的兜底证据。</summary>
    public static List<string> TitleBigrams(string? text)
    {
        var list = new List<string>();
        string value = text ?? "";
        for (int i = 0; i + 2 <= value.Length; i++)
        {
            string bigram = value.Substring(i, 2);
            if (!IsCjkPair(bigram)) continue;
            if (TitleStop.Contains(bigram)) continue;
            if (!list.Contains(bigram)) list.Add(bigram);
        }
        return list.Take(16).ToList();
    }

    static bool IsCjkPair(string value)
        => value.Length == 2 && value[0] >= '\u4e00' && value[0] <= '\u9fff'
           && value[1] >= '\u4e00' && value[1] <= '\u9fff';
}

/// <summary>实体图谱构建、扩展与 SVG 布局。纯本地。</summary>
public static class NexusGraphEngine
{
    public static (List<NexusGraphNode> Nodes, List<NexusGraphEdge> Edges) Rebuild(
        IEnumerable<NexusRecord> records, IEnumerable<NexusFact> facts, string selfName,
        int maxNodes, int maxEdges, int pruneDays = 0)
    {
        var nodes = new Dictionary<string, NexusGraphNode>(StringComparer.OrdinalIgnoreCase);
        var edges = new Dictionary<string, NexusGraphEdge>(StringComparer.OrdinalIgnoreCase);
        List<NexusFact> factList = facts?.Where(f => f != null).ToList() ?? new List<NexusFact>();
        var recordList = records?.ToList() ?? new List<NexusRecord>();

        foreach (NexusRecord record in recordList)
        {
            List<string> entities = record.Entities
                .Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 30)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(14)
                .ToList();
            if (entities.Count == 0) continue;
            DateTime seen = record.EndTime == default ? record.CreatedAt : record.EndTime;
            foreach (string entity in entities)
            {
                if (!nodes.TryGetValue(entity, out NexusGraphNode? node))
                {
                    node = new NexusGraphNode
                    {
                        Name = entity,
                        Kind = ClassifyNode(entity, selfName, null, record.Pinned || record.Level >= 4),
                        FirstSeen = seen,
                        LastSeen = seen,
                        Active = !record.Archived
                    };
                    nodes[entity] = node;
                }
                node.Count++;
                node.FirstSeen = node.FirstSeen == default || seen < node.FirstSeen ? seen : node.FirstSeen;
                node.LastSeen = node.LastSeen > seen ? node.LastSeen : seen;
                if (!record.Archived) node.Active = true;
                node.Pinned |= record.Pinned || record.Level >= 4;
                node.Core |= record.Level >= 5 || string.Equals(record.Kind, "core", StringComparison.OrdinalIgnoreCase);
                node.Activation += Math.Max(0, record.AccessCount);
                if (!node.RecordIds.Contains(record.Id)) node.RecordIds.Add(record.Id);
                if (node.RecordIds.Count > 40) node.RecordIds.RemoveAt(0);
            }
            for (int i = 0; i < entities.Count; i++)
            {
                for (int j = i + 1; j < entities.Count; j++)
                {
                    AddCooccurEdge(edges, entities[i], entities[j], record.Id, seen);
                }
            }
        }

        // 事实关系：把「主体/值」里出现的星体连成事实边，补上共现之外的语义关系。
        var nodeList = nodes.Values.ToList();
        foreach (NexusFact fact in factList)
        {
            DateTime seen = fact.UpdatedAt == default ? fact.CreatedAt : fact.UpdatedAt;
            var matched = nodeList
                .Where(n => IsMentioned(fact.Subject, n.Name) || IsMentioned(fact.Value, n.Name))
                .OrderByDescending(n => n.Count)
                .Take(8)
                .ToList();
            if (matched.Count == 0) continue;
            foreach (NexusGraphNode node in matched)
            {
                node.FactCount++;
                if (!node.FactIds.Contains(fact.Id)) node.FactIds.Add(fact.Id);
                if (node.FactIds.Count > 30) node.FactIds.RemoveAt(0);
                node.LastSeen = node.LastSeen > seen ? node.LastSeen : seen;
                node.Pinned |= fact.Pinned;
                node.Activation += Math.Max(0, fact.AccessCount);
            }
            for (int i = 0; i < matched.Count; i++)
            {
                for (int j = i + 1; j < matched.Count; j++)
                {
                    string key = EdgeKey(matched[i].Name, matched[j].Name);
                    if (!edges.TryGetValue(key, out NexusGraphEdge? edge))
                    {
                        edge = new NexusGraphEdge
                        {
                            A = key.Split('\u0001')[0],
                            B = key.Split('\u0001')[1],
                            Kind = "fact",
                            LastSeen = seen
                        };
                        edges[key] = edge;
                    }
                    edge.Kind = "fact";
                    edge.Weight += 2;
                    edge.Confidence = Math.Max(edge.Confidence, Math.Clamp(fact.Confidence, 0.1, 1.0));
                    edge.LastSeen = edge.LastSeen > seen ? edge.LastSeen : seen;
                    if (!edge.FactIds.Contains(fact.Id)) edge.FactIds.Add(fact.Id);
                }
            }
        }

        var degreeMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var neighborMap = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphEdge edge in edges.Values)
        {
            degreeMap[edge.A] = (degreeMap.TryGetValue(edge.A, out double a) ? a : 0) + edge.Weight;
            degreeMap[edge.B] = (degreeMap.TryGetValue(edge.B, out double b) ? b : 0) + edge.Weight;
            Neighbors(neighborMap, edge.A).Add(edge.B);
            Neighbors(neighborMap, edge.B).Add(edge.A);
        }
        foreach (NexusGraphNode node in nodes.Values)
        {
            double degree = degreeMap.TryGetValue(node.Name, out double d) ? d : 0;
            node.Weight = 1 + Math.Log(1 + node.Count) + Math.Log(1 + degree) * 0.55
                + Math.Log(1 + node.Activation) * 0.6;
            int neighbors = neighborMap.TryGetValue(node.Name, out HashSet<string>? list) ? list.Count : 0;
            double spanDays = node.FirstSeen == default || node.LastSeen == default
                ? 0
                : Math.Max(0, (node.LastSeen - node.FirstSeen).TotalDays);
            node.Importance = ImportanceOf(node, neighbors, spanDays);
        }

        // 回收：从未被回忆、很少出现、没有事实支撑的旧孤星；pin/core 永不删
        if (pruneDays > 0)
        {
            DateTime pruneBefore = DateTime.Now.AddDays(-pruneDays);
            var kept = new HashSet<string>(
                nodes.Values
                    .Where(n => n.Pinned || n.Core || n.Activation > 0 || n.Count > 2 || n.FactCount > 0
                                || n.LastSeen >= pruneBefore)
                    .Select(n => n.Name),
                StringComparer.OrdinalIgnoreCase);
            foreach (string name in nodes.Keys.Where(k => !kept.Contains(k)).ToList())
                nodes.Remove(name);
            foreach (string key in edges.Keys.ToList())
            {
                NexusGraphEdge edge = edges[key];
                if (!kept.Contains(edge.A) || !kept.Contains(edge.B)) edges.Remove(key);
            }
        }

        var topNodes = nodes.Values
            .OrderByDescending(x => x.Core)
            .ThenByDescending(x => x.Pinned)
            .ThenByDescending(x => x.Importance)
            .ThenByDescending(x => x.Count)
            .ThenByDescending(x => x.LastSeen)
            .Take(Math.Max(20, maxNodes))
            .ToList();
        var keep = new HashSet<string>(topNodes.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
        var topEdges = edges.Values
            .Where(e => keep.Contains(e.A) && keep.Contains(e.B))
            .OrderByDescending(e => e.Kind == "fact")
            .ThenByDescending(e => e.Weight)
            .Take(Math.Max(40, maxEdges))
            .ToList();
        return (topNodes, topEdges);
    }

    static HashSet<string> Neighbors(Dictionary<string, HashSet<string>> map, string name)
    {
        if (!map.TryGetValue(name, out HashSet<string>? set) || set == null)
            map[name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return set;
    }

    /// <summary>
    /// 星等：绝对分层，不再拿图内最高分归一化。出现次数、事实、被回忆次数、
    /// 存续天数、关系邻居各算一份；事实太少会压住高层，避免聊几句就三星。
    /// </summary>
    public static int ImportanceOf(NexusGraphNode node, int neighbors, double spanDays)
    {
        double score = Math.Min(Math.Max(0, node.Count), 60)
            + Math.Min(Math.Max(0, node.FactCount), 15) * 2.0
            + Math.Log(1 + Math.Max(0, node.Activation)) * 3.0
            + Math.Log(1 + Math.Max(0, spanDays)) * 2.5
            + Math.Min(Math.Max(0, neighbors), 10) * 0.1;
        int star = score switch
        {
            >= 60 => 5,
            >= 34 => 4,
            >= 20 => 3,
            >= 6 => 2,
            _ => 1
        };
        // 硬门槛：高层要稳定事实垫底，光靠出现次数/邻居凑不上去
        if (node.FactCount < 8) star = Math.Min(star, 4);
        if (node.FactCount < 3) star = Math.Min(star, 3);
        if (node.Count < 12 && node.FactCount == 0 && node.Activation < 3) star = Math.Min(star, 2);
        if (node.Pinned) star = Math.Max(star, 4);
        if (node.Core) star = 5;
        return Math.Clamp(star, 1, 5);
    }

    static void AddCooccurEdge(Dictionary<string, NexusGraphEdge> edges, string a, string b,
        string recordId, DateTime seen)
    {
        string key = EdgeKey(a, b);
        if (!edges.TryGetValue(key, out NexusGraphEdge? edge))
        {
            edge = new NexusGraphEdge
            {
                A = key.Split('\u0001')[0],
                B = key.Split('\u0001')[1],
                Kind = "cooccur",
                Confidence = 0.55,
                LastSeen = seen
            };
            edges[key] = edge;
        }
        edge.Weight++;
        edge.LastSeen = edge.LastSeen > seen ? edge.LastSeen : seen;
        if (!edge.RecordIds.Contains(recordId)) edge.RecordIds.Add(recordId);
        if (edge.RecordIds.Count > 20) edge.RecordIds.RemoveAt(0);
    }

    static string EdgeKey(string a, string b)
        => string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? a + "\u0001" + b : b + "\u0001" + a;

    static bool IsMentioned(string? text, string name)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(name) || name.Length < 2) return false;
        return text.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    public static NexusGraphView BuildView(
        List<NexusGraphNode> nodes, List<NexusGraphEdge> edges, int maxDisplay,
        double width, double height, string kind = "", string query = "",
        int minImportance = 0, bool coreOnly = false, bool includeIsolated = true,
        string edgeKind = "")
    {
        var view = new NexusGraphView
        {
            TotalNodes = nodes?.Count ?? 0,
            TotalEdges = edges?.Count ?? 0
        };
        if (nodes == null || nodes.Count == 0)
        {
            view.Summary = "星图还没有亮起";
            return view;
        }
        edges ??= new List<NexusGraphEdge>();
        string queryText = (query ?? "").Trim();
        string kindFilter = (kind ?? "").Trim();
        string edgeFilter = (edgeKind ?? "").Trim();
        var nodeMap = nodes.ToDictionary(n => n.Name, n => n, StringComparer.OrdinalIgnoreCase);
        var edgePool = edges
            .Where(e => nodeMap.ContainsKey(e.A) && nodeMap.ContainsKey(e.B)
                && (edgeFilter.Length == 0 || string.Equals(e.Kind, edgeFilter, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var candidates = nodes
            .Where(n => (kindFilter.Length == 0 || string.Equals(n.Kind, kindFilter, StringComparison.OrdinalIgnoreCase))
                && (minImportance <= 0 || n.Importance >= minImportance)
                && (!coreOnly || n.Pinned || n.Core)
                && (queryText.Length == 0 || n.Name.Contains(queryText, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var degree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphEdge edge in edgePool)
        {
            degree[edge.A] = (degree.TryGetValue(edge.A, out int a) ? a : 0) + edge.Weight;
            degree[edge.B] = (degree.TryGetValue(edge.B, out int b) ? b : 0) + edge.Weight;
        }
        if (!includeIsolated)
            candidates.RemoveAll(n => !degree.TryGetValue(n.Name, out int d) || d == 0);
        if (candidates.Count == 0)
        {
            view.Summary = "筛选后没有星体";
            return view;
        }

        var picked = candidates
            .OrderByDescending(n => degree.TryGetValue(n.Name, out int d) ? d : 0)
            .ThenByDescending(n => n.Importance)
            .ThenByDescending(n => n.Count)
            .Take(Math.Max(5, maxDisplay))
            .ToList();
        var keep = new HashSet<string>(picked.Select(n => n.Name), StringComparer.OrdinalIgnoreCase);
        var localEdges = edgePool.Where(e => keep.Contains(e.A) && keep.Contains(e.B)).ToList();
        List<NexusGraphNodeView> views = Layout(picked, localEdges, width, height,
            out List<NexusGraphEdgeView> edgeViews, out List<NexusGraphSectorView> sectors);

        foreach (NexusGraphNodeView node in views)
        {
            node.Degree = degree.TryGetValue(node.Name, out int d) ? d : 0;
            node.Isolated = node.Degree == 0;
        }
        AssignClusters(views, localEdges);

        view.Nodes = views;
        view.Edges = edgeViews;
        view.Sectors = sectors;
        view.Width = width;
        view.Height = height;
        view.VisibleNodes = views.Count;
        view.VisibleEdges = edgeViews.Count;
        view.PinnedCount = views.Count(n => n.Pinned);
        view.CoreCount = views.Count(n => n.Core);
        view.IsolatedCount = views.Count(n => n.Isolated);
        view.ClusterCount = views.Where(n => n.Cluster > 0).Select(n => n.Cluster).Distinct().Count();
        view.FactEdgeCount = localEdges.Count(e => e.Kind == "fact");
        view.Categories = views
            .GroupBy(n => n.Kind)
            .Select(g => new NexusGraphCategoryCount
            {
                Kind = g.Key,
                Label = KindLabel(g.Key),
                Count = g.Count(),
                Color = KindColor(g.Key)
            })
            .OrderBy(c => Array.IndexOf(KindOrder, c.Kind))
            .ToList();
        view.Summary = $"显示 {view.VisibleNodes}/{view.TotalNodes} 星体 · {view.VisibleEdges}/{view.TotalEdges} 连线 · {view.ClusterCount} 群落";
        return view;
    }

    public static readonly string[] KindOrder = { "self", "person", "group", "place", "work", "tech", "event", "concept" };

    public static string KindLabel(string kind) => kind switch
    {
        "self" => "自我",
        "person" => "人物",
        "group" => "群组",
        "place" => "地点",
        "work" => "作品",
        "tech" => "技术",
        "event" => "事件",
        _ => "概念"
    };

    public static string KindColor(string kind) => kind switch
    {
        "self" => "#0f766e",
        "person" => "#8b5cf6",
        "group" => "#f59e0b",
        "place" => "#3b82f6",
        "work" => "#ec4899",
        "tech" => "#06b6d4",
        "event" => "#ef4444",
        _ => "#10b981"
    };

    static readonly HashSet<string> ConceptWords = new(StringComparer.Ordinal)
    {
        "记忆", "时间", "今天", "昨天", "明天", "现在", "以后", "问题", "事情", "东西",
        "感觉", "心情", "天气", "世界", "生活", "工作", "学习", "聊天", "对话", "喜欢",
        "讨厌", "开心", "难过", "希望", "需要", "可以", "应该", "这样", "那样", "大家",
        "一切", "声音", "颜色", "名字", "内容", "消息", "记录", "关系", "系统",
        // 数学/科学里常被当成专名的词，别在人物档案里当成人
        "斐波那契", "毕达哥拉斯", "欧拉", "高斯", "黎曼", "傅里叶", "泰勒", "拉格朗日",
        "纳维", "斯托克斯", "柯西", "康托尔",
        // 群里的梗/口头梗，不当人名
        "守桥喵", "守桥", "泸定桥梗"
    };

    /// <summary>常见地名不带行政后缀，单独兜一层，避免被当成两字人名。</summary>
    static readonly HashSet<string> PlaceWords = new(StringComparer.Ordinal)
    {
        "北京", "上海", "天津", "重庆", "香港", "澳门", "台北", "深圳", "广州", "杭州",
        "成都", "武汉", "西安", "南京", "苏州", "厦门", "青岛", "长沙", "昆明", "三亚",
        "东京", "大阪", "京都", "首尔", "纽约", "伦敦", "巴黎", "柏林", "悉尼", "罗马"
    };

    public static string ClassifyNode(string name, string selfName, IEnumerable<string>? tags, bool important = false)
    {
        string value = (name ?? "").Trim();
        if (value.Length == 0) return "concept";
        string low = value.ToLowerInvariant();
        if ((!string.IsNullOrWhiteSpace(selfName) && string.Equals(value, selfName.Trim(), StringComparison.OrdinalIgnoreCase))
            || value is "我" or "自己" or "本喵" or "本尊" or "本人")
            return "self";
        if (low.Contains("群") || low.Contains("频道") || low.Contains("公会") || low.Contains("团队")
            || low.Contains("小队") || low.Contains("channel") || low.Contains("group") || low.Contains("team")
            || low.Contains("server") || low.Contains("公司"))
            return "group";
        if (low.StartsWith("qq", StringComparison.Ordinal) || (value.Length is >= 5 and <= 12 && value.All(char.IsDigit)))
            return "person";
        if (low.Contains("游戏") || low.Contains("电影") || low.Contains("动画") || low.Contains("漫画")
            || low.Contains("小说") || low.Contains("作品") || low.Contains("歌曲") || low.Contains("音乐")
            || low.Contains("剧集") || low.Contains("番剧") || low.Contains("绘画"))
            return "work";
        if (low.Contains("ai") || low.Contains("模型") || low.Contains("代码") || low.Contains("算法")
            || low.Contains("python") || low.Contains("java") || low.Contains("sql") || low.Contains("mcp")
            || low.Contains("插件") || low.Contains("框架") || low.Contains("程序") || low.Contains("api")
            || low.Contains("接口") || low.Contains("数据库") || low.Contains("向量") || low.Contains("系统"))
            return "tech";
        if (value.EndsWith("城", StringComparison.Ordinal) || value.EndsWith("市", StringComparison.Ordinal)
            || value.EndsWith("省", StringComparison.Ordinal) || value.EndsWith("村", StringComparison.Ordinal)
            || value.EndsWith("镇", StringComparison.Ordinal) || value.EndsWith("店", StringComparison.Ordinal)
            || value.EndsWith("馆", StringComparison.Ordinal) || value.EndsWith("园", StringComparison.Ordinal)
            || value.EndsWith("学校", StringComparison.Ordinal) || value.EndsWith("基地", StringComparison.Ordinal)
            || value.EndsWith("车站", StringComparison.Ordinal) || value.EndsWith("机场", StringComparison.Ordinal)
            || value.EndsWith("公园", StringComparison.Ordinal) || value.EndsWith("桥", StringComparison.Ordinal)
            || PlaceWords.Contains(value))
            return "place";
        if (low.Contains("生日") || low.Contains("纪念") || low.Contains("旅行") || low.Contains("会议")
            || low.Contains("节日") || low.Contains("活动") || low.Contains("事件") || low.Contains("约定")
            || low.Contains("吵架") || low.Contains("告白") || low.Contains("约会") || low.Contains("典礼")
            || low.Contains("聚会"))
            return "event";
        if (tags != null)
        {
            foreach (string tag in tags)
            {
                string t = (tag ?? "").ToLowerInvariant();
                if (t.Contains("人物") || t.Contains("角色") || t.Contains("person") || t.Contains("character")) return "person";
                if (t.Contains("群") || t.Contains("group")) return "group";
                if (t.Contains("地点") || t.Contains("place")) return "place";
                if (t.Contains("作品") || t.Contains("work")) return "work";
                if (t.Contains("技术") || t.Contains("tech")) return "tech";
                if (t.Contains("事件") || t.Contains("event")) return "event";
            }
        }
        if (IsCjkName(value) && !ConceptWords.Contains(value) && !HasConceptSuffix(value)) return "person";
        return "concept";
    }

    /// <summary>两到四字的中文概念词：带这些后缀的更像「东西」而不是人。</summary>
    static readonly string[] ConceptSuffixes =
    {
        "问题", "猜想", "定理", "方程", "悖论", "理论", "效应", "定律", "算法", "协议", "格式", "模型",
        "数列", "序列", "函数", "公式", "分布", "变换", "矩阵", "曲线"
    };

    static bool HasConceptSuffix(string value)
    {
        foreach (string suffix in ConceptSuffixes)
            if (value.Contains(suffix, StringComparison.Ordinal)) return true;
        return false;
    }

    static bool IsCjkName(string value)
        => value.Length is >= 2 and <= 4 && value.All(c => c >= '\u4e00' && c <= '\u9fff');

    /// <summary>
    /// 布局分派：类别多、节点多时按分类分扇区排布（有条理）；单类或少节点时走力导向。
    /// </summary>
    static List<NexusGraphNodeView> Layout(
        List<NexusGraphNode> picked, List<NexusGraphEdge> localEdges, double width, double height,
        out List<NexusGraphEdgeView> edgeViews, out List<NexusGraphSectorView> sectors)
    {
        sectors = new List<NexusGraphSectorView>();
        int kinds = picked.Select(x => x.Kind).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (picked.Count > 18 && kinds >= 2)
            return SectorLayout(picked, localEdges, width, height, out edgeViews, out sectors);
        return ForceLayout(picked, localEdges, width, height, out edgeViews);
    }

    static Dictionary<string, int> DegreeMap(List<NexusGraphEdge> edges)
    {
        var degree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphEdge edge in edges)
        {
            degree[edge.A] = (degree.TryGetValue(edge.A, out int a) ? a : 0) + edge.Weight;
            degree[edge.B] = (degree.TryGetValue(edge.B, out int b) ? b : 0) + edge.Weight;
        }
        return degree;
    }

    static Dictionary<string, double> RadiusMap(List<NexusGraphNode> nodes, Dictionary<string, int> degree)
    {
        int maxDegree = Math.Max(1, nodes.Max(x => degree.TryGetValue(x.Name, out int d) ? d : 0));
        var radii = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphNode node in nodes)
        {
            int deg = degree.TryGetValue(node.Name, out int d) ? d : 0;
            radii[node.Name] = 8 + node.Importance * 2.2 + (double)deg / maxDegree * 10;
        }
        return radii;
    }

    /// <summary>力导向 + 碰撞松弛：先弹开再推开重叠，避免一堆星体糊在一起。</summary>
    static List<NexusGraphNodeView> ForceLayout(
        List<NexusGraphNode> picked, List<NexusGraphEdge> localEdges, double width, double height,
        out List<NexusGraphEdgeView> edgeViews)
    {
        int n = picked.Count;
        var degree = DegreeMap(localEdges);
        var radii = RadiusMap(picked, degree);
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        var rng = new Random(20261028);
        double cx = width / 2, cy = height / 2;
        double ring = Math.Min(width, height) * 0.38;
        for (int i = 0; i < n; i++)
        {
            double angle = 2 * Math.PI * i / n + rng.NextDouble() * 0.3;
            double radius = ring * (0.5 + rng.NextDouble() * 0.5);
            positions[picked[i].Name] = (cx + Math.Cos(angle) * radius, cy + Math.Sin(angle) * radius);
        }

        double area = width * height;
        double k = Math.Sqrt(area / Math.Max(1, n)) * 0.72;
        for (int iteration = 0; iteration < 180; iteration++)
        {
            double temperature = 1.0 - iteration / 180.0;
            var disp = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
            foreach (NexusGraphNode node in picked) disp[node.Name] = (0, 0);

            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    string a = picked[i].Name, b = picked[j].Name;
                    var pa = positions[a];
                    var pb = positions[b];
                    double dx = pa.X - pb.X, dy = pa.Y - pb.Y;
                    double dist = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                    double force = k * k / dist;
                    double fx = dx / dist * force, fy = dy / dist * force;
                    disp[a] = (disp[a].X + fx, disp[a].Y + fy);
                    disp[b] = (disp[b].X - fx, disp[b].Y - fy);
                }
            }
            foreach (NexusGraphEdge edge in localEdges)
            {
                if (!positions.TryGetValue(edge.A, out var pa) || !positions.TryGetValue(edge.B, out var pb)) continue;
                double dx = pa.X - pb.X, dy = pa.Y - pb.Y;
                double dist = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                double force = (dist * dist / k) * Math.Min(1.8, 0.6 + edge.Weight * 0.08);
                double fx = dx / dist * force, fy = dy / dist * force;
                disp[edge.A] = (disp[edge.A].X - fx, disp[edge.A].Y - fy);
                disp[edge.B] = (disp[edge.B].X + fx, disp[edge.B].Y + fy);
            }
            foreach (NexusGraphNode node in picked)
            {
                var p = positions[node.Name];
                double gx = (cx - p.X) * 0.004, gy = (cy - p.Y) * 0.004;
                double dx = (disp[node.Name].X + gx) * 0.02 * temperature;
                double dy = (disp[node.Name].Y + gy) * 0.02 * temperature;
                double r = radii[node.Name] + 6;
                positions[node.Name] = (Math.Clamp(p.X + dx, r, width - r), Math.Clamp(p.Y + dy, r + 6, height - r - 4));
            }
        }

        RelaxOverlaps(picked, positions, radii, width, height, 12);
        return BuildViews(picked, localEdges, degree, positions, out edgeViews);
    }

    /// <summary>
    /// 分域布局：按类别把画布切成扇形，自我星居中，其余各自成域，按星等由内向外排。
    /// </summary>
    static List<NexusGraphNodeView> SectorLayout(
        List<NexusGraphNode> picked, List<NexusGraphEdge> localEdges, double width, double height,
        out List<NexusGraphEdgeView> edgeViews, out List<NexusGraphSectorView> sectors)
    {
        sectors = new List<NexusGraphSectorView>();
        var degree = DegreeMap(localEdges);
        var radii = RadiusMap(picked, degree);
        double cx = width / 2, cy = height / 2;
        double maxR = Math.Min(width, height) / 2 - 20;
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);

        NexusGraphNode? centerNode = picked.FirstOrDefault(n => string.Equals(n.Kind, "self", StringComparison.OrdinalIgnoreCase))
            ?? picked.OrderByDescending(n => n.Core).ThenByDescending(n => n.Importance).ThenByDescending(n => n.Count).FirstOrDefault();
        if (centerNode != null) positions[centerNode.Name] = (cx, cy);
        List<NexusGraphNode> rest = picked.Where(n => !ReferenceEquals(n, centerNode)).ToList();

        List<IGrouping<string, NexusGraphNode>> groups = rest
            .GroupBy(n => n.Kind)
            .OrderBy(g => Array.IndexOf(KindOrder, g.Key))
            .ToList();

        double gap = groups.Count > 1 ? 0.12 : 0.0;
        double available = 2 * Math.PI - gap * groups.Count;
        double weightSum = groups.Sum(g => Math.Max(1.0, g.Count()));
        double cursor = -Math.PI / 2;
        foreach (IGrouping<string, NexusGraphNode> group in groups)
        {
            double span = Math.Max(0.28, available * (Math.Max(1.0, group.Count()) / weightSum));
            double pad = Math.Min(0.14, span * 0.1);
            double start = cursor;
            List<NexusGraphNode> list = group
                .OrderByDescending(n => n.Importance)
                .ThenByDescending(n => n.Count)
                .ToList();

            double ringInner = 112;
            double ringStep = 84;
            double maxUsed = ringInner;
            int index = 0;
            while (index < list.Count && ringInner <= maxR)
            {
                double r = Math.Min(ringInner, maxR);
                double arc = Math.Max(1, span * r);
                double used = 0;
                bool placedAny = false;
                while (index < list.Count)
                {
                    NexusGraphNode node = list[index];
                    double diameter = radii[node.Name] * 2 + 12;
                    if (used + diameter > arc && used > 0) break;
                    double mid = (used + diameter / 2) / arc;
                    double angle = start + pad + mid * Math.Max(0, span - pad * 2);
                    positions[node.Name] = (cx + Math.Cos(angle) * r, cy + Math.Sin(angle) * r);
                    used += diameter;
                    maxUsed = Math.Max(maxUsed, r);
                    index++;
                    placedAny = true;
                }
                if (!placedAny) break;
                ringInner += ringStep;
            }
            if (index < list.Count)
            {
                int remain = list.Count - index;
                for (int k = 0; index < list.Count; index++, k++)
                {
                    double t = remain <= 1 ? 0.5 : (double)k / (remain - 1);
                    double angle = start + pad + t * Math.Max(0, span - pad * 2);
                    double r = Math.Min(maxR, Math.Max(maxUsed, ringInner));
                    positions[list[index].Name] = (cx + Math.Cos(angle) * r, cy + Math.Sin(angle) * r);
                }
            }

            double midAngle = start + span / 2;
            double captionR = Math.Min(maxR + 8, maxUsed + 26);
            sectors.Add(new NexusGraphSectorView
            {
                Kind = group.Key,
                Label = KindLabel(group.Key),
                Color = KindColor(group.Key),
                Count = group.Count(),
                X = Math.Clamp(cx + Math.Cos(midAngle) * captionR, 28, width - 28),
                Y = Math.Clamp(cy + Math.Sin(midAngle) * captionR, 18, height - 16)
            });
            cursor += span + gap;
        }

        RelaxOverlaps(picked, positions, radii, width, height, 8);
        return BuildViews(picked, localEdges, degree, positions, out edgeViews);
    }

    static void RelaxOverlaps(List<NexusGraphNode> nodes,
        Dictionary<string, (double X, double Y)> positions, Dictionary<string, double> radii,
        double width, double height, int passes)
    {
        for (int pass = 0; pass < passes; pass++)
        {
            bool moved = false;
            for (int i = 0; i < nodes.Count; i++)
            {
                for (int j = i + 1; j < nodes.Count; j++)
                {
                    string a = nodes[i].Name, b = nodes[j].Name;
                    if (!positions.TryGetValue(a, out var pa) || !positions.TryGetValue(b, out var pb)) continue;
                    double min = radii.GetValueOrDefault(a, 10) + radii.GetValueOrDefault(b, 10) + 8;
                    double dx = pb.X - pa.X, dy = pb.Y - pa.Y;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist >= min) continue;
                    if (dist < 0.01)
                    {
                        dx = (i + 1) * 0.7;
                        dy = (j + 1) * 0.7;
                        dist = Math.Sqrt(dx * dx + dy * dy);
                    }
                    double push = (min - dist) / 2 + 0.5;
                    double ux = dx / dist, uy = dy / dist;
                    positions[a] = (pa.X - ux * push, pa.Y - uy * push);
                    positions[b] = (pb.X + ux * push, pb.Y + uy * push);
                    moved = true;
                }
            }
            foreach (NexusGraphNode node in nodes)
            {
                if (!positions.TryGetValue(node.Name, out var p)) continue;
                double r = radii.GetValueOrDefault(node.Name, 10) + 6;
                positions[node.Name] = (Math.Clamp(p.X, r, width - r), Math.Clamp(p.Y, r + 6, height - r - 4));
            }
            if (!moved) break;
        }
    }

    static List<NexusGraphNodeView> BuildViews(
        List<NexusGraphNode> picked, List<NexusGraphEdge> localEdges,
        Dictionary<string, int> degree, Dictionary<string, (double X, double Y)> positions,
        out List<NexusGraphEdgeView> edgeViews)
    {
        edgeViews = new List<NexusGraphEdgeView>();
        var radii = RadiusMap(picked, degree);
        var views = new List<NexusGraphNodeView>();
        foreach (NexusGraphNode node in picked)
        {
            int deg = degree.TryGetValue(node.Name, out int d) ? d : 0;
            string kindLabel = KindLabel(node.Kind);
            if (!positions.TryGetValue(node.Name, out var pos)) pos = (0, 0);
            views.Add(new NexusGraphNodeView
            {
                Name = node.Name,
                Kind = node.Kind,
                KindLabel = kindLabel,
                Degree = deg,
                Count = node.Count,
                Importance = node.Importance,
                Activation = node.Activation,
                Pinned = node.Pinned,
                Core = node.Core,
                Active = node.Active,
                SourceCount = node.RecordIds.Count,
                FactCount = node.FactCount,
                Isolated = deg == 0,
                ShowLabel = picked.Count <= 32 || node.Importance >= 3,
                FirstSeenText = node.FirstSeen == default ? "—" : node.FirstSeen.ToString("yyyy-MM-dd"),
                LastSeenText = node.LastSeen == default ? "—" : node.LastSeen.ToString("MM-dd HH:mm"),
                X = pos.X,
                Y = pos.Y,
                Radius = radii[node.Name],
                Color = KindColor(node.Kind),
                Tooltip = $"{node.Name} · {kindLabel} · 重要度 {node.Importance} · 出现 {node.Count} 次 · 激活 {node.Activation} 次 · 来源 {node.RecordIds.Count} 条 · 事实 {node.FactCount} 条"
            });
        }
        var posByName = views.ToDictionary(x => x.Name, x => x, StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphEdge edge in localEdges)
        {
            if (!posByName.TryGetValue(edge.A, out NexusGraphNodeView? a)) continue;
            if (!posByName.TryGetValue(edge.B, out NexusGraphNodeView? b)) continue;
            bool fact = string.Equals(edge.Kind, "fact", StringComparison.OrdinalIgnoreCase);
            edgeViews.Add(new NexusGraphEdgeView
            {
                A = edge.A,
                B = edge.B,
                Kind = fact ? "fact" : "cooccur",
                KindLabel = fact ? "事实" : "共现",
                X1 = a.X,
                Y1 = a.Y,
                X2 = b.X,
                Y2 = b.Y,
                Weight = edge.Weight,
                Opacity = Math.Min(0.72, 0.12 + edge.Weight * 0.035),
                Color = fact ? "#f59e0b" : "#94a3b8",
                Tooltip = $"{edge.A} ↔ {edge.B} · {(fact ? "事实" : "共现")} {edge.Weight} 次 · 置信 {edge.Confidence:0.00}"
            });
        }
        return views;
    }

    static void AssignClusters(List<NexusGraphNodeView> views, List<NexusGraphEdge> edges)
    {
        var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (NexusGraphNodeView node in views)
            adjacency[node.Name] = new List<string>();
        foreach (NexusGraphEdge edge in edges)
        {
            if (adjacency.TryGetValue(edge.A, out List<string>? a)) a.Add(edge.B);
            if (adjacency.TryGetValue(edge.B, out List<string>? b)) b.Add(edge.A);
        }
        var byName = views.ToDictionary(v => v.Name, v => v, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cluster = 0;
        foreach (NexusGraphNodeView start in views)
        {
            if (visited.Contains(start.Name) || !adjacency.TryGetValue(start.Name, out List<string>? links) || links.Count == 0)
                continue;
            cluster++;
            var queue = new Queue<string>();
            queue.Enqueue(start.Name);
            visited.Add(start.Name);
            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (byName.TryGetValue(current, out NexusGraphNodeView? node)) node.Cluster = cluster;
                foreach (string next in adjacency[current])
                {
                    if (visited.Add(next)) queue.Enqueue(next);
                }
            }
        }
    }
}
