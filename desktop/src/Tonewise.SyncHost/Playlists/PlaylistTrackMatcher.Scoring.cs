using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Playlists;

public static partial class PlaylistTrackMatcher
{
    [Flags]
    internal enum VersionQualifiers
    {
        None = 0,
        Remix = 1 << 0,
        Instrumental = 1 << 1,
        Karaoke = 1 << 2,
        Acoustic = 1 << 3,
        Acapella = 1 << 4,
        Demo = 1 << 5,
        Cover = 1 << 6,
        SpeedMod = 1 << 7,
        Live = 1 << 8,
    }

    internal const VersionQualifiers HardBlockQualifierMask =
        VersionQualifiers.Instrumental
        | VersionQualifiers.Karaoke
        | VersionQualifiers.Acapella
        | VersionQualifiers.Demo
        | VersionQualifiers.Cover
        | VersionQualifiers.SpeedMod;

    internal const VersionQualifiers SoftFallbackQualifierMask =
        VersionQualifiers.Remix
        | VersionQualifiers.Acoustic;

    internal readonly record struct StructuralMarkers(
        HashSet<string> Numbers,
        HashSet<string> Romans,
        HashSet<string> CjkOrdinals
    );

    internal readonly record struct TitleVariantInfo(
        string Normalized,
        string Compact,
        StructuralMarkers Markers,
        int Tier
    );

    internal sealed class IndexedTrack
    {
        public LocalLibraryTrackRef Track { get; }
        public int OriginalIndex { get; }
        public VersionQualifiers Qualifiers { get; }
        public VersionQualifiers HardQualifiers => Qualifiers & HardBlockQualifierMask;
        public VersionQualifiers SoftQualifiers => Qualifiers & SoftFallbackQualifierMask;
        public bool HasAlbumRemix { get; }
        public bool HasAlbumLive { get; }
        public bool IsLive => ((Qualifiers & VersionQualifiers.Live) != 0) || HasAlbumLive;
        public HashSet<string> PrimaryArtistTokens { get; }
        public HashSet<string> PerformerCreditTokens { get; }
        public HashSet<string> AllCreditTokens { get; }
        public bool AllowComposerOnlyMatch { get; }
        public string CombinedCreditFlat { get; }
        public string PrimaryArtistKey { get; }
        public string NormalizedAlbum { get; }
        public int LosslessTier { get; }
        public IReadOnlyList<TitleVariantInfo> TitleVariantInfos { get; }
        public StructuralMarkers WorkAndTitleMarkers { get; }
        internal ClassicalSignature? ClassicalSig { get; }

        public IndexedTrack(LocalLibraryTrackRef track, int originalIndex)
        {
            Track = track;
            OriginalIndex = originalIndex;

            string preNormTitle = PreNormalizeUnicode(track.Title);
            Qualifiers = ExtractVersionQualifiersFromPreNorm(preNormTitle);
            string preNormAlbum = PreNormalizeUnicode(track.Album);
            VersionQualifiers albumQualifiers = ExtractVersionQualifiersFromPreNorm(preNormAlbum);
            HasAlbumRemix = (albumQualifiers & VersionQualifiers.Remix) != 0;
            HasAlbumLive = (albumQualifiers & VersionQualifiers.Live) != 0
                || (!string.IsNullOrEmpty(preNormAlbum) && AlbumLiveExtraRegex().IsMatch(preNormAlbum));

            PrimaryArtistTokens = ExtractArtistTokens(track.ArtistsDisplay);
            var performerTokens = new HashSet<string>(PrimaryArtistTokens, StringComparer.Ordinal);
            bool hasUsefulAlbumArtist = false;
            if (!string.IsNullOrWhiteSpace(track.AlbumArtist))
            {
                var albumArtistTokens = ExtractArtistTokens(track.AlbumArtist);
                foreach (string aat in albumArtistTokens)
                {
                    if (!string.IsNullOrEmpty(aat) && !PlaceholderArtists.Contains(aat))
                    {
                        performerTokens.Add(aat);
                        hasUsefulAlbumArtist = true;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(track.ConductorsDisplay))
            {
                foreach (string ct in ExtractArtistTokens(track.ConductorsDisplay))
                {
                    if (!string.IsNullOrEmpty(ct) && !PlaceholderArtists.Contains(ct))
                    {
                        performerTokens.Add(ct);
                    }
                }
            }
            PerformerCreditTokens = performerTokens;

            HashSet<string>? composerTokens = !string.IsNullOrWhiteSpace(track.ComposersDisplay)
                ? ExtractArtistTokens(track.ComposersDisplay)
                : null;
            AllowComposerOnlyMatch = composerTokens is { Count: > 0 }
                && ShouldAllowComposerOnlyMatch(track, performerTokens, composerTokens);

            AllCreditTokens = new HashSet<string>(performerTokens, StringComparer.Ordinal);
            if (AllowComposerOnlyMatch && composerTokens is not null)
            {
                AllCreditTokens.UnionWith(composerTokens);
            }

            string combinedRaw = $"{track.ArtistsDisplay} {(hasUsefulAlbumArtist ? track.AlbumArtist : "")} {track.ConductorsDisplay} {(AllowComposerOnlyMatch ? track.ComposersDisplay : "")}";
            CombinedCreditFlat = NormalizeTokenText(combinedRaw);
            PrimaryArtistKey = BuildCanonicalArtistKey(PrimaryArtistTokens, AllCreditTokens);
            NormalizedAlbum = NormalizeAlbum(track.Album);
            LosslessTier = GetLosslessTier(track.RelPath, track.FullPath);

            var variants = new List<TitleVariantInfo>(4);
            var seenNorm = new HashSet<string>(StringComparer.Ordinal);

            void AddVariant(string norm, int tier)
            {
                if (string.IsNullOrEmpty(norm)) return;
                if (!seenNorm.Add(norm))
                {
                    for (int i = 0; i < variants.Count; i++)
                    {
                        if (string.Equals(variants[i].Normalized, norm, StringComparison.Ordinal) && tier > variants[i].Tier)
                        {
                            variants[i] = variants[i] with { Tier = tier };
                        }
                    }
                    return;
                }
                string compact = CompactText(norm);
                variants.Add(new TitleVariantInfo(norm, compact, ExtractStructuralMarkers(norm), tier));
            }

            bool hasWorkName = !string.IsNullOrWhiteSpace(track.WorkName);
            bool hasMovementName = !string.IsNullOrWhiteSpace(track.MovementName);
            string cachedNormTitle = NormalizeTitle(track.Title);
            string cachedNormWork = hasWorkName ? NormalizeTitle(track.WorkName) : "";
            string cachedNormMovement = hasMovementName ? NormalizeTitle(track.MovementName) : "";
            bool hasDistinctMovement = hasWorkName && hasMovementName && IsDistinctNormalizedMovement(cachedNormWork, cachedNormMovement);
            var titleVariants = NormalizeClassicalTitleVariants(track.Title);
            if (titleVariants.Count > 0)
            {
                AddVariant(titleVariants[0], 1000);
                for (int i = 1; i < titleVariants.Count; i++)
                {
                    if (!hasWorkName || !IsGenericClassicalMovementLabel(titleVariants[i]))
                    {
                        AddVariant(titleVariants[i], 970);
                    }
                }
            }

            if (hasWorkName)
            {
                var workVariants = NormalizeClassicalTitleVariants(track.WorkName);
                if (!hasDistinctMovement)
                {
                    if (workVariants.Count > 0)
                    {
                        AddVariant(workVariants[0], 985);
                        for (int i = 1; i < workVariants.Count; i++)
                        {
                            if (!IsGenericClassicalMovementLabel(workVariants[i]))
                            {
                                AddVariant(workVariants[i], 965);
                            }
                        }
                    }
                }
                else if (workVariants.Count > 0 && titleVariants.Count > 0 && !titleVariants[0].Contains(workVariants[0], StringComparison.Ordinal))
                {
                    AddVariant(NormalizeTitle($"{track.WorkName} {track.Title}"), 985);
                }

                if (hasMovementName)
                {
                    AddVariant(NormalizeTitle($"{track.WorkName} {track.MovementName}"), 990);
                    if (!IsGenericClassicalMovementLabel(cachedNormMovement))
                    {
                        AddVariant(cachedNormMovement, 970);
                    }
                }
            }
            else if (hasMovementName)
            {
                if (!IsGenericClassicalMovementLabel(cachedNormMovement))
                {
                    AddVariant(cachedNormMovement, 970);
                }
            }

            TitleVariantInfos = variants;

            var workTitleBuilder = new StringBuilder(cachedNormTitle.Length + cachedNormWork.Length + cachedNormMovement.Length + 4);
            if (cachedNormTitle.Length > 0) workTitleBuilder.Append(cachedNormTitle).Append(' ');
            if (cachedNormWork.Length > 0) workTitleBuilder.Append(cachedNormWork).Append(' ');
            if (cachedNormMovement.Length > 0) workTitleBuilder.Append(cachedNormMovement);
            WorkAndTitleMarkers = ExtractStructuralMarkers(workTitleBuilder.ToString().Trim());

            ClassicalSig = AllowComposerOnlyMatch
                ? ExtractClassicalSignature(
                    track.Title,
                    track.WorkName,
                    track.MovementName,
                    rawArtist: $"{track.ArtistsDisplay} {track.AlbumArtist} {track.ConductorsDisplay}",
                    composersDisplay: track.ComposersDisplay)
                : null;
        }
    }

    private static bool IsDistinctNormalizedMovement(string workNorm, string movNorm)
    {
        if (string.IsNullOrEmpty(workNorm) || string.IsNullOrEmpty(movNorm))
        {
            return false;
        }
        if (string.Equals(workNorm, movNorm, StringComparison.Ordinal))
        {
            return false;
        }
        return !movNorm.Contains(workNorm, StringComparison.Ordinal)
               && !workNorm.Contains(movNorm, StringComparison.Ordinal);
    }

    internal readonly record struct CandidateRank(
        int TitleScore,
        int ArtistScore,
        int LiveMatchScore,
        int AlbumScore,
        int DurationScore,
        int LosslessTier,
        int SampleRateHz,
        int OriginalIndex
    ) : IComparable<CandidateRank>
    {
        public int CompareTo(CandidateRank other)
        {
            int c = TitleScore.CompareTo(other.TitleScore);
            if (c != 0) return c;
            c = ArtistScore.CompareTo(other.ArtistScore);
            if (c != 0) return c;
            c = LiveMatchScore.CompareTo(other.LiveMatchScore);
            if (c != 0) return c;
            c = AlbumScore.CompareTo(other.AlbumScore);
            if (c != 0) return c;
            c = DurationScore.CompareTo(other.DurationScore);
            if (c != 0) return c;
            c = LosslessTier.CompareTo(other.LosslessTier);
            if (c != 0) return c;
            c = SampleRateHz.CompareTo(other.SampleRateHz);
            if (c != 0) return c;
            return other.OriginalIndex.CompareTo(OriginalIndex);
        }
    }

    private const uint LcmapSimplifiedChinese = 0x02000000;

    private static readonly HashSet<string> RomanMovementTokens = new(StringComparer.Ordinal)
    {
        "i", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x", "xi", "xii"
    };

    private static readonly HashSet<string> GenericClassicalMovementWords = new(StringComparer.Ordinal)
    {
        "allegro", "adagio", "andante", "presto", "largo", "lento", "moderato", "vivace",
        "allegretto", "prestissimo", "larghetto", "adagietto", "grave", "scherzo", "menuetto",
        "menuet", "minuet", "minuetto", "finale", "prelude", "praeludium", "overture",
        "ouverture", "act", "scene", "part", "introduction", "introduzione", "coda", "rondo",
        "aria", "trio", "variation", "variations", "movement", "satz", "intermezzo",
        "interlude", "prologue", "epilogue", "no", "nr", "op", "non", "troppo", "molto",
        "ma", "con", "brio", "moto", "assai", "cantabile", "maestoso", "giocoso",
        "sostenuto", "grazioso", "espressivo", "lamentoso", "spirito", "fuoco", "piu",
        "poco", "quasi", "vivacissimo", "tranquillo", "pesante", "appassionato", "animato",
        "e", "et", "un", "a", "in", "the", "de", "la", "di", "da", "il", "and", "or",
        "mit", "sehr", "nicht", "zu", "doch"
    };

    internal static bool IsGenericClassicalMovementLabel(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized) || ContainsEastAsianScript(normalized)) return false;
        int tokenCount = 0;
        foreach (string token in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            tokenCount++;
            if (IsAsciiDigits(token) || RomanMovementTokens.Contains(token) || GenericClassicalMovementWords.Contains(token))
            {
                continue;
            }
            return false;
        }
        return tokenCount > 0;
    }

    private static readonly HashSet<string> PlaceholderArtists = new(StringComparer.Ordinal)
    {
        "various artists", "various", "va", "群星", "合辑",
        "unknown artist", "unknown", "未知艺术家", "未知歌手"
    };

    private static readonly HashSet<string> CreditStopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "von", "van", "de", "la", "der", "den", "des", "di", "da", "del",
        "orchestra", "philharmonic", "philharmoniker", "symphony", "sinfonieorchester",
        "ensemble", "quartet", "quintet", "trio", "choir", "chorus", "band", "chamber",
        "royal", "london", "berlin", "vienna", "new", "york", "national", "state",
        "radio", "feat", "with", "featuring", "presents"
    };

    private static readonly Lazy<IReadOnlyList<string>> NormalizedWhitelist = new(() =>
        ArtistEntitySplitter.Whitelist
            .Concat(["Brand X Music"])
            .Select(PreNormalizeUnicode)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length)
            .ToList());

    internal static string PreNormalizeUnicode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        string s = raw.Replace('\u00A0', ' ').Trim();
        s = ToSimplifiedChinese(s);
        s = FoldCjkVariants(s);
        s = s.Normalize(NormalizationForm.FormKC);
        s = FoldLatinDiacriticsAndLowercase(s);
        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    private static string FoldCjkVariants(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        StringBuilder? sb = null;
        for (int i = 0; i < input.Length; i++)
        {
            char mapped = input[i] switch
            {
                '妳' => '你',
                '牠' => '它',
                '祂' => '他',
                '裡' or '裏' => '里',
                '臺' => '台',
                '峯' => '峰',
                '煙' => '烟',
                '豔' => '艳',
                '啟' => '启',
                '迴' => '回',
                '遊' => '游',
                '麼' or '麽' => '么',
                '爲' => '为',
                '衛' => '卫',
                '歷' or '曆' => '历',
                '餘' => '余',
                '後' => '后',
                '麵' => '面',
                '髮' or '發' => '发',
                '隻' => '只',
                '準' => '准',
                '雲' => '云',
                '鐘' or '鍾' => '钟',
                '衝' => '冲',
                '劃' => '划',
                '畫' => '画',
                '藉' => '借',
                '乾' => '干',
                '鬆' => '松',
                '係' => '系',
                '範' => '范',
                '複' or '覆' => '复',
                '穀' => '谷',
                '闆' => '板',
                '夥' => '伙',
                // Japanese Shinjitai -> Simplified Chinese equivalents (not folded by zh-CN LCMapStringEx)
                '譲' => '让',
                '薫' => '薰',
                '増' => '增',
                '児' => '儿',
                '満' => '满',
                '姫' => '姬',
                '沢' => '泽',
                '広' => '广',
                '竜' => '龙',
                '桜' => '樱',
                '絵' => '绘',
                '黒' => '黑',
                '辺' => '边',
                '実' => '实',
                '伝' => '传',
                '闘' => '斗',
                '鉄' => '铁',
                '剣' => '剑',
                '気' => '气',
                '駅' => '站',
                '郷' => '乡',
                '斉' => '齐',
                '斎' => '斋',
                '滝' => '泷',
                '蛍' => '萤',
                '聴' => '听',
                _ => input[i],
            };
            if (mapped != input[i] && sb is null)
            {
                sb = new StringBuilder(input.Length);
                sb.Append(input, 0, i);
            }
            sb?.Append(mapped);
        }
        return sb is null ? input : sb.ToString();
    }

    private static readonly Dictionary<string, string[]> CjkArtistAliases = BuildCjkArtistAliases();

    private static Dictionary<string, string[]> BuildCjkArtistAliases()
    {
        var groups = new[]
        {
            new[] { "周杰伦", "jay chou" },
            new[] { "陈奕迅", "eason chan" },
            new[] { "王菲", "faye wong" },
            new[] { "林俊杰", "jj lin" },
            new[] { "邓紫棋", "gem", "g e m" },
            new[] { "张学友", "jacky cheung" },
            new[] { "张国荣", "leslie cheung" },
            new[] { "五月天", "mayday" },
            new[] { "蔡依林", "jolin tsai" },
            new[] { "孙燕姿", "stefanie sun" },
            new[] { "陶喆", "david tao" },
            new[] { "王力宏", "leehom wang" },
            new[] { "梁静茹", "fish leong" },
            new[] { "莫文蔚", "karen mok" },
            new[] { "刘德华", "andy lau" },
            new[] { "张惠妹", "a mei", "amei" },
            new[] { "邓丽君", "teresa teng" },
            new[] { "方大同", "khalil fong" },
            new[] { "林忆莲", "sandy lam" },
            new[] { "梅艳芳", "anita mui" },
            new[] { "谭咏麟", "alan tam" },
            new[] { "陈百强", "danny chan" },
            new[] { "李宗盛", "jonathan lee" },
            new[] { "罗大佑", "lo ta yu" },
            new[] { "周华健", "wakin chau" },
            new[] { "张信哲", "jeff chang" },
            new[] { "刘若英", "rene liu" },
            new[] { "伍佰", "wu bai" },
            new[] { "田馥甄", "hebe tien" },
            new[] { "林宥嘉", "yoga lin" },
            new[] { "萧敬腾", "jam hsiao" },
            new[] { "杨千嬅", "miriam yeung" },
            new[] { "容祖儿", "joey yung" },
            new[] { "古巨基", "leo ku" },
            new[] { "李克勤", "hacken lee" },
            new[] { "谢霆锋", "nicholas tse" },
            new[] { "张敬轩", "hins cheung" },
            new[] { "周深", "zhou shen" },
            new[] { "薛之谦", "joker xue" },
            new[] { "李荣浩", "ronghao li" },
            new[] { "毛不易", "mao buyi" },
            new[] { "苏打绿", "sodagreen", "鱼丁糸", "oaeen" },
            new[] { "告五人", "accusefive" },
            new[] { "草东没有派对", "no party for cao dong" },
            new[] { "万能青年旅店", "omnipotent youth society" },
            new[] { "落日飞车", "sunset rollercoaster" },
            new[] { "新裤子", "new pants" },
            new[] { "逃跑计划", "escape plan" },
            new[] { "动力火车", "power station" },
            new[] { "蔡琴", "tsai chin" },
            new[] { "齐秦", "chyi chin" },
            new[] { "齐豫", "chyi yu" },
            new[] { "费玉清", "fei yu ching" },
            new[] { "任贤齐", "richie jen" },
            new[] { "光良", "michael wong" },
            new[] { "戴佩妮", "penny tai" },
            new[] { "陈绮贞", "cheer chen" },
            new[] { "徐佳莹", "lala hsu" },
            new[] { "魏如萱", "waa wei" },
            new[] { "卢广仲", "crowd lu" },
            new[] { "韦礼安", "weibird" },
            new[] { "张杰", "jason zhang" },
            new[] { "张靓颖", "jane zhang" },
            new[] { "林子祥", "george lam" },
            new[] { "叶倩文", "sally yeh" },
            new[] { "许冠杰", "sam hui" },
            new[] { "郑秀文", "sammi cheng" },
            new[] { "陈慧琳", "kelly chen" },
            new[] { "梁咏琪", "gigi leung" },
            new[] { "黎明", "leon lai" },
            new[] { "郭富城", "aaron kwok" },
            new[] { "安溥", "张悬", "anpu", "deserts chang" },
            new[] { "黄丽玲", "a lin", "alin" },
            new[] { "袁娅维", "tia ray" },
            new[] { "李健", "li jian" },
            new[] { "那英", "na ying" },
            new[] { "韩红", "han hong" },
            new[] { "林志炫", "terry lin" },
            new[] { "杨宗纬", "aska yang" },
            new[] { "曹格", "gary chaw" },
            new[] { "范晓萱", "mavis fan" },
            new[] { "许茹芸", "valen hsu" },
            new[] { "华晨宇", "hua chenyu" },
            new[] { "郁可唯", "yisa yu" },
            new[] { "凤凰传奇", "phoenix legend" },
            new[] { "林家谦", "terence lam" },
            new[] { "卫兰", "janice vidal" },
            new[] { "谢安琪", "kay tse" },
            new[] { "陈粒", "chen li" },
            new[] { "赵雷", "zhao lei" },
            new[] { "宋冬野", "song dongye" },
            new[] { "崔健", "cui jian" },
            new[] { "许巍", "xu wei" },
            new[] { "朴树", "pu shu" },
            new[] { "汪峰", "wang feng" },
            new[] { "窦唯", "dou wei" },
            new[] { "张楚", "zhang chu" },
            new[] { "郑钧", "zheng jun" },
            new[] { "痛仰", "miserable faith" },
            new[] { "黑豹", "黑豹乐队" },
            new[] { "飞儿乐团", "f i r", "fir" },
            new[] { "s h e", "she" },
            new[] { "петр ильич чайковский", "чайковский", "pyotr ilyich tchaikovsky", "tchaikovsky" },
            new[] { "сергей васильевич рахманинов", "рахманинов", "sergei rachmaninoff", "rachmaninoff", "rachmaninov" },
            new[] { "дмитрий дмитриевич шостакович", "шостакович", "dmitri shostakovich", "shostakovich" },
            new[] { "сергей сергеевич прокофьев", "прокофьев", "sergei prokofiev", "prokofiev" },
            new[] { "игорь федорович стравинский", "стравинский", "igor stravinsky", "stravinsky" },
            new[] { "модест петрович мусоргский", "мусоргский", "modest mussorgsky", "mussorgsky" },
            new[] { "николай андреевич римский корсаков", "римский корсаков", "nikolai rimsky korsakov", "rimsky korsakov" },
            new[] { "john cougar", "john cougar mellencamp", "john mellencamp" },
            new[] { "snoop doggy dogg", "snoop dogg" },
            new[] { "puff daddy", "p diddy", "diddy" },
            new[] { "久石让", "久石譲", "joe hisaishi", "hisaishi joe" },
            new[] { "坂本龙一", "ryuichi sakamoto", "sakamoto ryuichi" },
            new[] { "梅林茂", "shigeru umebayashi", "umebayashi shigeru" },
            new[] { "谭盾", "tan dun" },
            new[] { "泽野弘之", "hiroyuki sawano", "sawano hiroyuki" },
            new[] { "马友友", "yo yo ma" },
            new[] { "朗朗", "郎朗", "lang lang" },
            new[] { "王羽佳", "yuja wang" },
            new[] { "喜多郎", "kitaro" },
            new[] { "川井宪次", "kenji kawai" },
            new[] { "菅野洋子", "yoko kanno" },
            new[] { "鹭巢诗郎", "shiro sagisu" },
            new[] { "梶浦由记", "yuki kajiura" },
            new[] { "神前晓", "satoru kosaki" },
            new[] { "上原ひろみ", "上原广美", "hiromi uehara", "hiromi" },
            new[] { "吉森信", "makoto yoshimori" },
            new[] { "和田薰", "kaoru wada" },
            new[] { "增田俊郎", "toshio masuda" },
            new[] { "横山菁儿", "seiji yokoyama" },
            new[] { "中村由利子", "yuriko nakamura" },
            new[] { "武满彻", "toru takemitsu" },
            new[] { "植松伸夫", "nobuo uematsu" },
            new[] { "佐藤直纪", "naoki sato" },
            new[] { "光宗信吉", "shinkichi mitsumune" },
            new[] { "大谷幸", "kow otani", "ko otani" },
            new[] { "菊池俊辅", "shunsuke kikuchi" },
            new[] { "麻枝准", "jun maeda" },
            new[] { "西村由纪江", "yukie nishimura" },
            new[] { "姬神", "himekami" },
            new[] { "大岛满", "大島ミチル", "michiru oshima" },
            new[] { "大野克夫", "大野克夫バンド", "katsuo ohno", "katsuo ono" },
            new[] { "岩崎琢", "taku iwasaki" },
            new[] { "田中公平", "kohei tanaka" },
            new[] { "加藤达也", "tatsuya kato" },
            new[] { "吉田兄弟", "yoshida brothers" },
            new[] { "林有三", "yuzo hayashi" },
            new[] { "都留教博", "norihiro tsuru" },
            new[] { "岩代太郎", "taro iwashiro" },
            new[] { "高梨康治", "yasuharu takanashi" },
            new[] { "横山克", "masaru yokoyama" },
            new[] { "村松崇继", "takatsugu muramatsu" },
            new[] { "河野伸", "shin kono" },
            new[] { "宗次郎", "sojiro" },
            new[] { "阵内一真", "kazuma jinnouchi" },
            new[] { "野见祐二", "yuji nomi" },
            new[] { "佐桥俊彦", "toshihiko sahashi" },
            new[] { "朝川朋之", "tomoyuki asakawa" },
            new[] { "山下康介", "kosuke yamashita" },
            new[] { "菊谷知树", "tomoki kikuya" },
            new[] { "西乡宪一郎", "kenichiro saigo" },
            new[] { "井内龙次", "ryuji iuchi" },
            new[] { "오준성", "吴俊成", "oh joon sung", "oh joonsung" },
            new[] { "정경화", "郑京和", "kyung wha chung" },
            new[] { "苏聪", "cong su", "su cong" },
            new[] { "黄霑", "james wong" },
            new[] { "陈光荣", "comfort chan", "chan kwong wing", "kwong wing chan" },
            new[] { "三宝", "san bao" },
            new[] { "赵季平", "zhao jiping", "jiping zhao" },
            new[] { "顾嘉辉", "joseph koo" },
            new[] { "黎小田", "michael lai" },
            new[] { "卢冠廷", "lowell lo" },
            new[] { "袁卓繁", "richard yuen" },
            new[] { "金培达", "peter kam" },
            new[] { "黄英华", "raymond wong" },
            new[] { "陈勋奇", "frankie chan" },
            new[] { "鲍比达", "chris babida" },
            new[] { "雷颂德", "mark lui" },
            new[] { "贾鹏芳", "jia peng fang", "jia pengfang" },
            new[] { "сергей хмелевский", "sergey khmelevsky", "sergei khmelevsky" },
            new[] { "святослав рихтер", "святослав теофилович рихтер", "sviatoslav richter" },
            new[] { "давид федорович ойстрах", "давид ойстрах", "david oistrakh" },
            new[] { "российский национальный оркестр", "russian national orchestra" },
            new[] { "юлия лежнева", "julia lezhneva" },
            new[] { "анатолий угорский", "anatol ugorski" },
            new[] { "李云迪", "yundi li", "yundi" },
            new[] { "张昊辰", "haochen zhang" },
            new[] { "内田光子", "mitsuko uchida" },
            new[] { "小川典子", "noriko ogawa" },
            new[] { "铃木雅明", "masaaki suzuki" },
        };

        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);

        void MergeGroup(IEnumerable<string> rawAliases)
        {
            var normalized = new List<string>();
            foreach (string raw in rawAliases)
            {
                string norm = NormalizeTokenText(raw);
                if (norm.Length < 2 || PlaceholderArtists.Contains(norm)) continue;
                if (!normalized.Contains(norm, StringComparer.Ordinal))
                {
                    normalized.Add(norm);
                }
            }
            if (normalized.Count < 2) return;

            var mergedSet = new HashSet<string>(normalized, StringComparer.Ordinal);
            foreach (string key in normalized)
            {
                if (map.TryGetValue(key, out string[]? existingGroup))
                {
                    mergedSet.UnionWith(existingGroup);
                }
            }
            string[] mergedArray = [.. mergedSet];
            foreach (string key in mergedArray)
            {
                map[key] = mergedArray;
            }
        }

        foreach (string[] group in groups)
        {
            MergeGroup(group);
        }
        foreach (var canonicalGroup in ArtistEntitySplitter.GetCanonicalAliasGroups())
        {
            MergeGroup(canonicalGroup);
        }
        return map;
    }

    private static readonly Dictionary<string, string[]> CollectiveArtistAliases = new(StringComparer.Ordinal)
    {
        ["two steps from hell"] = ["thomas bergersen", "nick phoenix"],
        ["immediate music"] = ["yoav goren", "jeffrey fayman", "aleksandar dimitrijevic", "richard friedman"],
        ["audiomachine"] = ["paul dinletir", "kevin rix"],
        ["brand x music"] = ["john sponsler", "tom gire"],
        ["secret garden"] = ["rolf lovland"],
    };

    internal static void ExpandCjkArtistAliases(HashSet<string> tokens)
    {
        if (tokens.Count == 0) return;
        List<string>? extra = null;
        foreach (string t in tokens)
        {
            if (CjkArtistAliases.TryGetValue(t, out string[]? aliases))
            {
                extra ??= [];
                extra.AddRange(aliases);
            }
            if (CollectiveArtistAliases.TryGetValue(t, out string[]? collective))
            {
                extra ??= [];
                extra.AddRange(collective);
            }
        }
        if (extra is not null)
        {
            foreach (string a in extra)
            {
                tokens.Add(a);
            }
        }
    }

    private static string ToSimplifiedChinese(string input)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(input)) return input;

        bool hasCjkOrCompat = false;
        foreach (char c in input)
        {
            if (c >= '\u3400')
            {
                hasCjkOrCompat = true;
                break;
            }
        }
        if (!hasCjkOrCompat) return input;

        try
        {
            char[] dest = new char[input.Length + 4];
            int written = LCMapStringEx(
                "zh-CN",
                LcmapSimplifiedChinese,
                input,
                input.Length,
                dest,
                dest.Length,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);
            return written > 0 ? new string(dest, 0, written) : input;
        }
        catch
        {
            return input;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int LCMapStringEx(
        string lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        [Out] char[] lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    private static string FoldLatinDiacriticsAndLowercase(string input)
    {
        string lower = input.ToLowerInvariant();
        bool needsFold = false;
        for (int i = 0; i < lower.Length; i++)
        {
            char c = lower[i];
            if (c is 'ß' or 'æ' or 'œ' or 'ø' or 'ł' or 'đ' or 'ð' or 'þ' or 'ё'
                || (c >= '\u0300' && c <= '\u036F')
                || (c >= '\u00C0' && c <= '\u024F')
                || (c >= '\u1E00' && c <= '\u1EFF'))
            {
                needsFold = true;
                break;
            }
        }
        if (!needsFold)
        {
            return lower;
        }

        // Only allocate/decompose at string level when Latin-extended or combining chars exist;
        // restrict FormD stripping strictly to Latin-extended spans so Japanese kana dakuten (が/ぱ) stays intact.
        var sb = new StringBuilder(lower.Length);
        int iRun = 0;
        while (iRun < lower.Length)
        {
            char c = lower[iRun];
            switch (c)
            {
                case 'ß': sb.Append("ss"); iRun++; continue;
                case 'æ': sb.Append("ae"); iRun++; continue;
                case 'œ': sb.Append("oe"); iRun++; continue;
                case 'ø': sb.Append('o'); iRun++; continue;
                case 'ł': sb.Append('l'); iRun++; continue;
                case 'đ': sb.Append('d'); iRun++; continue;
                case 'ð': sb.Append('d'); iRun++; continue;
                case 'þ': sb.Append("th"); iRun++; continue;
                case 'ё': sb.Append('е'); iRun++; continue;
            }

            if (c >= '\u0300' && c <= '\u036F')
            {
                iRun++;
                continue;
            }

            if ((c >= '\u00C0' && c <= '\u024F') || (c >= '\u1E00' && c <= '\u1EFF'))
            {
                int start = iRun;
                iRun++;
                while (iRun < lower.Length)
                {
                    char nc = lower[iRun];
                    if ((nc >= '\u00C0' && nc <= '\u024F') || (nc >= '\u1E00' && nc <= '\u1EFF'))
                    {
                        iRun++;
                    }
                    else
                    {
                        break;
                    }
                }
                string decomposed = lower.AsSpan(start, iRun - start).ToString().Normalize(NormalizationForm.FormD);
                for (int d = 0; d < decomposed.Length; d++)
                {
                    char dc = decomposed[d];
                    if (CharUnicodeInfo.GetUnicodeCategory(dc) != UnicodeCategory.NonSpacingMark)
                    {
                        sb.Append(dc);
                    }
                }
            }
            else
            {
                sb.Append(c);
                iRun++;
            }
        }

        return sb.ToString();
    }

    internal static string NormalizePreNormalizedTokenText(string preNorm)
    {
        if (string.IsNullOrWhiteSpace(preNorm)) return "";
        var sb = new StringBuilder(preNorm.Length);
        bool prevSpace = true;
        foreach (char c in preNorm)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u02BC')
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    internal static string StripEditionDecorations(string preNorm)
    {
        if (string.IsNullOrWhiteSpace(preNorm)) return "";
        string s = DashEditionSuffixRegex().Replace(preNorm, "");
        s = FeaturingParenRegex().Replace(s, " ");
        s = RemasterSuffixRegex().Replace(s, " ");
        s = SingleSuffixRegex().Replace(s, " ");
        return s.Trim();
    }

    internal static string CompactText(string normalized) =>
        string.IsNullOrEmpty(normalized) ? "" : normalized.Replace(" ", "", StringComparison.Ordinal);

    internal static bool ContainsEastAsianScript(string s)
    {
        foreach (char c in s)
        {
            if ((c >= '\u4E00' && c <= '\u9FFF')
                || (c >= '\u3400' && c <= '\u4DBF')
                || (c >= '\u3040' && c <= '\u30FF')
                || (c >= '\u31F0' && c <= '\u31FF')
                || (c >= '\uAC00' && c <= '\uD7AF')
                || (c >= '\u1100' && c <= '\u11FF')
                || (c >= '\u3130' && c <= '\u318F'))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsCjkNumeralChar(char c) =>
        c is '一' or '二' or '三' or '四' or '五' or '六' or '七' or '八' or '九' or '十' or '零' or '百' or '千';

    internal static VersionQualifiers ExtractVersionQualifiers(string? raw) =>
        ExtractVersionQualifiersFromPreNorm(PreNormalizeUnicode(raw));

    internal static VersionQualifiers ExtractVersionQualifiersFromPreNorm(string preNorm)
    {
        if (string.IsNullOrEmpty(preNorm)) return VersionQualifiers.None;
        var q = VersionQualifiers.None;

        if (RemixQualifierRegex().IsMatch(preNorm) || preNorm.Contains("混音", StringComparison.Ordinal))
            q |= VersionQualifiers.Remix;

        if (InstrumentalQualifierRegex().IsMatch(preNorm)
            || preNorm.Contains("伴奏", StringComparison.Ordinal)
            || preNorm.Contains("纯音乐", StringComparison.Ordinal)
            || preNorm.Contains("消音", StringComparison.Ordinal)
            || preNorm.Contains("无人声", StringComparison.Ordinal)
            || preNorm.Contains("乐器版", StringComparison.Ordinal))
            q |= VersionQualifiers.Instrumental;

        if (KaraokeQualifierRegex().IsMatch(preNorm) || preNorm.Contains("卡拉ok", StringComparison.Ordinal))
            q |= VersionQualifiers.Karaoke;

        if (AcousticQualifierRegex().IsMatch(preNorm)
            || preNorm.Contains("不插电", StringComparison.Ordinal)
            || preNorm.Contains("木吉他版", StringComparison.Ordinal))
            q |= VersionQualifiers.Acoustic;

        if (AcapellaQualifierRegex().IsMatch(preNorm)
            || preNorm.Contains("清唱", StringComparison.Ordinal)
            || preNorm.Contains("阿卡贝拉", StringComparison.Ordinal))
            q |= VersionQualifiers.Acapella;

        if (DemoQualifierRegex().IsMatch(preNorm) || preNorm.Contains("小样", StringComparison.Ordinal))
            q |= VersionQualifiers.Demo;

        if (CoverQualifierRegex().IsMatch(preNorm) || preNorm.Contains("翻唱", StringComparison.Ordinal))
            q |= VersionQualifiers.Cover;

        if (SpeedModQualifierRegex().IsMatch(preNorm)
            || preNorm.Contains("变速", StringComparison.Ordinal)
            || preNorm.Contains("加速版", StringComparison.Ordinal)
            || preNorm.Contains("降调", StringComparison.Ordinal))
            q |= VersionQualifiers.SpeedMod;

        if (LiveQualifierRegex().IsMatch(preNorm)
            || preNorm.Contains("现场", StringComparison.Ordinal)
            || preNorm.Contains("演唱会", StringComparison.Ordinal)
            || preNorm.Contains("音乐会", StringComparison.Ordinal))
            q |= VersionQualifiers.Live;

        return q;
    }

    internal static StructuralMarkers ExtractStructuralMarkers(string normalized)
    {
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        var romans = new HashSet<string>(StringComparer.Ordinal);
        var cjkOrdinals = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new StructuralMarkers(numbers, romans, cjkOrdinals);
        }

        foreach (string token in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsAsciiDigits(token))
            {
                string trimmed = token.TrimStart('0');
                numbers.Add(trimmed.Length == 0 ? "0" : trimmed);
            }
            else if (RomanMovementTokens.Contains(token))
            {
                romans.Add(token);
            }
        }

        foreach (Match m in CjkOrdinalRegex().Matches(normalized))
        {
            cjkOrdinals.Add(m.Value);
        }

        return new StructuralMarkers(numbers, romans, cjkOrdinals);
    }

    private static bool IsAsciiDigits(string token)
    {
        if (token.Length == 0) return false;
        foreach (char c in token)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    internal static bool AreSoftQualifiersCompatible(
        VersionQualifiers seedSoft,
        IndexedTrack cand,
        out bool isSoftFallback)
    {
        if (seedSoft == cand.SoftQualifiers)
        {
            isSoftFallback = false;
            return true;
        }
        if (seedSoft == VersionQualifiers.Remix
            && cand.SoftQualifiers == VersionQualifiers.None
            && cand.HasAlbumRemix)
        {
            isSoftFallback = false;
            return true;
        }
        if (seedSoft == VersionQualifiers.None && cand.SoftQualifiers != VersionQualifiers.None)
        {
            isSoftFallback = true;
            return true;
        }
        isSoftFallback = false;
        return false;
    }

    internal static bool AreStructurallyCompatible(StructuralMarkers a, StructuralMarkers b)
    {
        if (a.Numbers.Count > 0 && b.Numbers.Count > 0
            && !a.Numbers.IsSubsetOf(b.Numbers) && !b.Numbers.IsSubsetOf(a.Numbers))
        {
            return false;
        }

        if (a.Romans.Count > 0 && b.Romans.Count > 0
            && !a.Romans.IsSubsetOf(b.Romans) && !b.Romans.IsSubsetOf(a.Romans))
        {
            return false;
        }

        if (a.CjkOrdinals.Count > 0 && b.CjkOrdinals.Count > 0
            && !a.CjkOrdinals.IsSubsetOf(b.CjkOrdinals) && !b.CjkOrdinals.IsSubsetOf(a.CjkOrdinals))
        {
            return false;
        }

        return true;
    }

    internal static bool IsPlaceholderOnlyArtist(HashSet<string> tokens)
    {
        if (tokens.Count == 0) return true;
        foreach (string t in tokens)
        {
            if (!string.IsNullOrEmpty(t) && !PlaceholderArtists.Contains(t))
            {
                return false;
            }
        }
        return true;
    }

    internal static IReadOnlyList<string> ExtractSignificantCreditWords(HashSet<string> tokens)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (string token in tokens)
        {
            if (string.IsNullOrEmpty(token) || PlaceholderArtists.Contains(token)) continue;
            foreach (string w in token.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (CreditStopWords.Contains(w) || PlaceholderArtists.Contains(w)) continue;
                bool keep = ContainsEastAsianScript(w) ? w.Length >= 2 : w.Length >= 4;
                if (keep) words.Add(w);
            }
        }
        return words.ToList();
    }

    private static string BuildCanonicalArtistKey(HashSet<string> primaryTokens, HashSet<string> allCreditTokens)
    {
        var source = !IsPlaceholderOnlyArtist(primaryTokens)
            ? primaryTokens
            : (!IsPlaceholderOnlyArtist(allCreditTokens) ? allCreditTokens : null);
        if (source is null) return "";

        return string.Join("|", source.Where(t => !PlaceholderArtists.Contains(t)).OrderBy(t => t, StringComparer.Ordinal));
    }

    private static readonly HashSet<string> KnownClassicalComposers = new(StringComparer.Ordinal)
    {
        "johann sebastian bach", "j s bach", "bach",
        "ludwig van beethoven", "beethoven",
        "wolfgang amadeus mozart", "mozart",
        "frederic chopin", "chopin",
        "johannes brahms", "brahms",
        "joseph haydn", "haydn",
        "franz schubert", "schubert",
        "robert schumann", "schumann",
        "franz liszt", "liszt",
        "claude debussy", "debussy",
        "maurice ravel", "ravel",
        "pyotr ilyich tchaikovsky", "peter iljitsch tschaikowsky", "tchaikovsky", "чайковский", "петр ильич чайковский",
        "sergei rachmaninoff", "sergei rachmaninov", "rachmaninoff", "rachmaninov",
        "antonio vivaldi", "vivaldi",
        "gustav mahler", "mahler",
        "antonin dvorak", "dvorak",
        "dmitri shostakovich", "shostakovich",
        "sergei prokofiev", "sergei prokofieff", "prokofiev",
        "igor stravinsky", "stravinsky",
        "felix mendelssohn", "mendelssohn",
        "george frideric handel", "georg friedrich handel", "handel",
        "richard wagner", "wagner",
        "giuseppe verdi", "verdi",
        "giacomo puccini", "puccini",
        "georges bizet", "bizet",
        "edouard lalo", "lalo",
        "camille saint saens", "saint saens",
        "jean sibelius", "sibelius",
        "edward elgar", "elgar",
        "edvard grieg", "grieg",
        "bela bartok", "bartok",
        "erik satie", "satie",
        "alexander scriabin", "scriabin",
        "nikolai rimsky korsakov", "rimsky korsakov",
        "modest mussorgsky", "mussorgsky",
        "alexander borodin", "borodin",
        "domenico scarlatti", "scarlatti",
        "max bruch", "bruch",
        "pablo de sarasate", "sarasate",
        "niccolo paganini", "paganini",
        "anton webern", "webern",
        "alban berg", "berg",
        "arnold schoenberg", "schoenberg",
        "richard strauss", "johann strauss", "johann strauss ii",
        "sergei lyapunov", "lyapunov",
        "alexander glazunov", "glazunov",
        "nikolai medtner", "medtner",
        "aram khachaturian", "khachaturian",
        "gabriel faure", "faure",
        "gioachino rossini", "rossini",
        "pietro mascagni", "mascagni",
        "fritz kreisler", "kreisler",
        "bedrich smetana", "smetana",
        "jules massenet", "massenet",
        "francois couperin", "couperin",
        "joaquin rodrigo", "rodrigo",
        "enrique granados", "granados",
        "henryk mikolaj gorecki", "gorecki",
        "ralph vaughan williams", "vaughan williams",
        "gustav holst", "holst",
        "samuel barber", "barber",
        "carl orff", "orff",
        "giovanni pierluigi da palestrina", "palestrina",
        "arcangelo corelli", "corelli",
        "henry purcell", "purcell",
        "luigi boccherini", "boccherini",
        "georges enescu", "enescu",
        "ernest chausson", "chausson",
        "hector berlioz", "berlioz",
        "charles gounod", "gounod",
        "gaetano donizetti", "donizetti",
        "ruggero leoncavallo", "leoncavallo",
        "leo delibes", "delibes",
        "claudio monteverdi", "monteverdi",
        "henryk wieniawski", "wieniawski",
        "eugene ysaye", "ysaye",
        "aaron copland", "copland",
        "anton bruckner", "bruckner",
        "cesar franck", "franck",
        "jacques offenbach", "offenbach",
        "johann pachelbel", "pachelbel",
        "georg philipp telemann", "telemann",
        "jean philippe rameau", "rameau",
        "tomaso albinoni", "albinoni",
        "carl nielsen", "nielsen",
        "leos janacek", "janacek",
        "isaac albeniz", "albeniz",
        "ottorino respighi", "respighi",
        "paul hindemith", "hindemith",
        "astor piazzolla", "piazzolla",
        "heitor villa lobos", "villa lobos",
        "carl maria von weber", "weber",
        "johann strauss i", "josef strauss",
        "alfred schnittke", "schnittke",
        "myroslav skoryk", "skoryk",
        "arvo part", "part",
        "philip glass", "max richter", "ludovico einaudi",
        "ennio morricone", "john williams", "hans zimmer", "howard shore", "james horner",
        "joe hisaishi", "久石让", "久石譲",
        "ryuichi sakamoto", "坂本龙一",
        "alexandre desplat", "tan dun", "谭盾",
        "shigeru umebayashi", "梅林茂",
        "toru takemitsu", "武满彻",
        "nobuo uematsu", "植松伸夫",
        "kaoru wada", "和田薰",
        "makoto yoshimori", "吉森信",
        "toshio masuda", "增田俊郎",
        "seiji yokoyama", "横山菁儿",
        "yuki kajiura", "梶浦由记",
        "yoko kanno", "菅野洋子",
        "kenji kawai", "川井宪次",
        "hiroyuki sawano", "泽野弘之",
        "shiro sagisu", "鹭巢诗郎",
        "naoki sato", "佐藤直纪",
        "shinkichi mitsumune", "光宗信吉",
        "kow otani", "大谷幸",
        "shunsuke kikuchi", "菊池俊辅",
        "michiru oshima", "大岛满",
        "taku iwasaki", "岩崎琢",
        "kohei tanaka", "田中公平",
        "taro iwashiro", "岩代太郎",
        "yasuharu takanashi", "高梨康治",
        "masaru yokoyama", "横山克",
        "cong su", "苏聪",
        "zhao jiping", "赵季平",
        "james wong", "黄霑",
        "joseph koo", "顾嘉辉",
        "michael lai", "黎小田",
        "comfort chan", "陈光荣",
        "peter kam", "金培达",
        "san bao", "三宝",
        "sergey khmelevsky", "sergei khmelevsky", "сергей хмелевский",
    };

    private static readonly string[] EnsembleCreditIndicators =
    [
        "orchestra", "philharmonic", "philharmoniker", "symphony", "sinfonie",
        "ensemble", "quartet", "quintet", "trio", "choir", "chorus",
        "交响", "爱乐", "管弦", "乐团", "合唱",
    ];

    private static readonly string[] ClassicalRepertoireKeywords =
    [
        "symphon", "concerto", "sonata", "nocturne", "etude", "prelude", "fugue",
        "suite", "quartet", "quintet", "trio", "serenade", "waltz", "valse",
        "mazurka", "polonaise", "impromptu", "rhapsody", "overture", "ouverture",
        "requiem", "cantata", "oratorio", "opera", "aria", "adagio", "allegro",
        "andante", "largo", "presto", "scherzo", "minuet", "menuet", "rondo",
        "variation", "fantasia", "fantasy", "ballade", "berceuse", "barcarolle",
        "intermezzo", "partita", "toccata", "sonatina", "divertimento", "caprice",
        "capriccio", "humoresque", "elegy", "elegie", "romance", "pavane",
        "bolero", "gymnopedie", "gnossienne", "clair de lune", "arabesque",
        "canon", "passacaglia", "chaconne", "stabat mater", "ave maria",
        "交响", "协奏", "奏鸣", "夜曲", "练习曲", "前奏曲", "赋格", "组曲",
        "四重奏", "小夜曲", "圆舞曲", "狂想曲", "序曲", "安魂曲", "乐章", "变奏曲",
    ];

    internal static bool IsSoundtrackGenre(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return false;
        string preNorm = PreNormalizeUnicode(genre);
        return SoundtrackGenreRegex().IsMatch(preNorm)
            || preNorm.Contains("stage & screen", StringComparison.Ordinal)
            || preNorm.Contains("配乐", StringComparison.Ordinal)
            || preNorm.Contains("原声", StringComparison.Ordinal);
    }

    private static bool HasEnsembleCredit(HashSet<string> performerTokens)
    {
        foreach (string token in performerTokens)
        {
            foreach (string indicator in EnsembleCreditIndicators)
            {
                if (token.Contains(indicator, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasClassicalRepertoireSignal(string? title, string? workName, string? movementName)
    {
        string combined = PreNormalizeUnicode($"{title} {workName} {movementName}");
        if (string.IsNullOrEmpty(combined)) return false;
        if (ClassicalCatalogueRegex().IsMatch(combined)) return true;

        foreach (string kw in ClassicalRepertoireKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasKnownClassicalComposer(HashSet<string> composerTokens)
    {
        foreach (string ct in composerTokens)
        {
            if (KnownClassicalComposers.Contains(ct))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ShouldAllowComposerOnlyMatch(
        LocalLibraryTrackRef track,
        HashSet<string> performerTokens,
        HashSet<string> composerTokens)
    {
        if (IsSoundtrackGenre(track.Genre)) return true;
        if (!string.IsNullOrWhiteSpace(track.ConductorsDisplay)) return true;
        if (HasEnsembleCredit(performerTokens)) return true;
        if (HasClassicalRepertoireSignal(track.Title, track.WorkName, track.MovementName)) return true;
        return HasKnownClassicalComposer(composerTokens);
    }

    internal static int ScoreArtistMatch(
        HashSet<string> seedTokens,
        string seedFlat,
        IndexedTrack cand,
        IReadOnlyList<string>? truncatedPrefixes = null)
    {
        var effectiveSeedTokens = seedTokens.Where(t => !string.IsNullOrEmpty(t) && !PlaceholderArtists.Contains(t)).ToList();
        if (effectiveSeedTokens.Count == 0 && (truncatedPrefixes is null || truncatedPrefixes.Count == 0)) return 0;

        var nonPlaceholderCandTokens = cand.AllCreditTokens
            .Where(t => !string.IsNullOrEmpty(t) && !PlaceholderArtists.Contains(t))
            .ToList();
        if (nonPlaceholderCandTokens.Count == 0) return 0;

        int score = 0;
        bool matchedPerformer = false;
        var seedMatchedSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (string st in effectiveSeedTokens)
        {
            if (cand.AllCreditTokens.Contains(st))
            {
                score += 4;
                seedMatchedSet.Add(st);
                if (cand.PerformerCreditTokens.Contains(st))
                {
                    matchedPerformer = true;
                }
                continue;
            }

            int bestSingleTokenScore = 0;
            bool tokenMatchedPerformer = false;
            foreach (string ct in nonPlaceholderCandTokens)
            {
                int candScore = 0;
                if (IsWholeWordContainment(st, ct) || IsInitialSurnameMatch(st, ct))
                {
                    candScore = 3;
                }
                else if (bestSingleTokenScore < 2 && IsFuzzyArtistTokenMatch(st, ct))
                {
                    candScore = 2;
                }

                if (candScore > bestSingleTokenScore)
                {
                    bestSingleTokenScore = candScore;
                    tokenMatchedPerformer = cand.PerformerCreditTokens.Contains(ct);
                }
                else if (candScore > 0 && candScore == bestSingleTokenScore && cand.PerformerCreditTokens.Contains(ct))
                {
                    tokenMatchedPerformer = true;
                }
            }

            if (bestSingleTokenScore > 0)
            {
                score += bestSingleTokenScore;
                seedMatchedSet.Add(st);
                if (tokenMatchedPerformer)
                {
                    matchedPerformer = true;
                }
            }
        }

        if (truncatedPrefixes is { Count: > 0 })
        {
            foreach (string prefix in truncatedPrefixes)
            {
                if (seedMatchedSet.Contains(prefix)) continue;

                bool hit = false;
                bool hitPerformer = false;
                foreach (string ct in nonPlaceholderCandTokens)
                {
                    if (MatchesTruncatedPrefix(prefix, ct))
                    {
                        hit = true;
                        if (cand.PerformerCreditTokens.Contains(ct))
                        {
                            hitPerformer = true;
                            break;
                        }
                    }
                }

                if (hit)
                {
                    score += 3;
                    seedMatchedSet.Add(prefix);
                    if (hitPerformer)
                    {
                        matchedPerformer = true;
                    }
                }
            }
        }

        if (score > 0
            && cand.PrimaryArtistTokens.Count > 0
            && seedMatchedSet.Count == effectiveSeedTokens.Count
            && effectiveSeedTokens.Count == cand.PrimaryArtistTokens.Count
            && effectiveSeedTokens.All(st => cand.PrimaryArtistTokens.Contains(st)))
        {
            score += 1;
        }

        if (score > 0 && matchedPerformer)
        {
            score += 1;
        }

        if (score == 0
            && !string.IsNullOrEmpty(seedFlat)
            && !PlaceholderArtists.Contains(seedFlat)
            && !string.IsNullOrEmpty(cand.CombinedCreditFlat)
            && IsWholeWordContainment(seedFlat, cand.CombinedCreditFlat))
        {
            score = 1;
        }

        return score;
    }

    private static bool IsWholeWordContainment(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        string shorter = a.Length <= b.Length ? a : b;
        string longer = a.Length <= b.Length ? b : a;

        bool minLenOk = ContainsEastAsianScript(shorter) ? shorter.Length >= 2 : shorter.Length >= 3;
        if (!minLenOk) return false;

        if (ContainsEastAsianScript(shorter))
        {
            return longer.Contains(shorter, StringComparison.Ordinal);
        }

        int idx = 0;
        while ((idx = longer.IndexOf(shorter, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || longer[idx - 1] == ' ';
            int end = idx + shorter.Length;
            bool rightOk = end == longer.Length || longer[end] == ' ';
            if (leftOk && rightOk) return true;
            idx++;
        }
        return false;
    }

    private static bool IsInitialSurnameMatch(string a, string b)
    {
        if (ContainsEastAsianScript(a) || ContainsEastAsianScript(b)) return false;
        if (!a.Contains(' ', StringComparison.Ordinal) || !b.Contains(' ', StringComparison.Ordinal)) return false;

        string[] wa = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] wb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (wa.Length < 2 || wb.Length < 2) return false;

        string surnameA = wa[^1];
        string surnameB = wb[^1];
        if (surnameA.Length < 3 || !string.Equals(surnameA, surnameB, StringComparison.Ordinal)) return false;

        string[] shorterFirst = wa.Length <= wb.Length ? wa[..^1] : wb[..^1];
        string[] longerFirst = wa.Length <= wb.Length ? wb[..^1] : wa[..^1];
        if (shorterFirst.Length != longerFirst.Length) return false;

        for (int i = 0; i < shorterFirst.Length; i++)
        {
            string f1 = shorterFirst[i];
            string f2 = longerFirst[i];
            if (string.Equals(f1, f2, StringComparison.Ordinal)) continue;
            if (f1.Length == 1 && f2.StartsWith(f1[0])) continue;
            if (f2.Length == 1 && f1.StartsWith(f2[0])) continue;
            return false;
        }
        return true;
    }

    internal readonly record struct FuzzyArtistKeyEntry(
        string Key,
        bool HasSpace,
        uint CharMask,
        string[] LongWords,
        uint[] LongWordMasks,
        string Surname,
        uint SurnameMask,
        List<IndexedTrack> Tracks
    );

    internal static uint ComputeAsciiLetterMask(ReadOnlySpan<char> text)
    {
        uint mask = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= 'a' && c <= 'z')
            {
                mask |= 1u << (c - 'a');
            }
            else if (c >= '0' && c <= '9')
            {
                mask |= 1u << 26;
            }
            else if (c == ' ')
            {
                mask |= 1u << 27;
            }
            else
            {
                mask |= 1u << 28;
            }
        }
        return mask;
    }

    internal static bool IsLevenshteinAtLeast80(ReadOnlySpan<char> a, uint maskA, ReadOnlySpan<char> b, uint maskB)
    {
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return false;
        int maxAllowedDist = maxLen / 5;
        if (Math.Abs(a.Length - b.Length) > maxAllowedDist) return false;
        int minDiffChars = Math.Max(BitOperations.PopCount(maskA & ~maskB), BitOperations.PopCount(maskB & ~maskA));
        if (minDiffChars > maxAllowedDist) return false;
        return BoundedLevenshtein(a, b, maxAllowedDist) <= maxAllowedDist;
    }

    internal static FuzzyArtistKeyEntry BuildFuzzyArtistKeyEntry(string key, List<IndexedTrack> tracks)
    {
        bool hasSpace = key.Contains(' ', StringComparison.Ordinal);
        uint charMask = ComputeAsciiLetterMask(key);
        if (!hasSpace)
        {
            return new FuzzyArtistKeyEntry(key, false, charMask, [], [], "", 0, tracks);
        }

        string[] rawWords = key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var longWordList = new List<string>(rawWords.Length);
        for (int i = 0; i < rawWords.Length; i++)
        {
            if (rawWords[i].Length >= 5)
            {
                longWordList.Add(rawWords[i]);
            }
        }
        string[] longWords = longWordList.Count > 0 ? [.. longWordList] : [];
        uint[] longWordMasks = longWords.Length > 0
            ? Array.ConvertAll(longWords, static w => ComputeAsciiLetterMask(w))
            : [];

        int lastSpace = key.LastIndexOf(' ');
        string sur = key[(lastSpace + 1)..];
        string surname = sur.Length >= 7 ? sur : "";
        uint surnameMask = surname.Length >= 7 ? ComputeAsciiLetterMask(surname) : 0;

        return new FuzzyArtistKeyEntry(key, true, charMask, longWords, longWordMasks, surname, surnameMask, tracks);
    }

    internal static bool IsFuzzyArtistQueryMatchEntry(
        string q,
        bool qHasSpace,
        uint qMask,
        string[] qLongWords,
        uint[] qLongWordMasks,
        string qSurname,
        uint qSurnameMask,
        in FuzzyArtistKeyEntry entry)
    {
        if (q.Length < 5 || entry.Key.Length < 5 || ContainsEastAsianScript(q) || ContainsEastAsianScript(entry.Key))
        {
            return false;
        }

        if (IsLevenshteinAtLeast80(q, qMask, entry.Key, entry.CharMask))
        {
            return true;
        }

        if (!qHasSpace && entry.HasSpace)
        {
            for (int i = 0; i < entry.LongWords.Length; i++)
            {
                if (IsLevenshteinAtLeast80(q, qMask, entry.LongWords[i], entry.LongWordMasks[i]))
                {
                    return true;
                }
            }
        }
        else if (qHasSpace && !entry.HasSpace)
        {
            for (int i = 0; i < qLongWords.Length; i++)
            {
                if (IsLevenshteinAtLeast80(entry.Key, entry.CharMask, qLongWords[i], qLongWordMasks[i]))
                {
                    return true;
                }
            }
        }
        else if (qHasSpace && entry.HasSpace)
        {
            if (qSurname.Length >= 7 && entry.Surname.Length >= 7
                && IsLevenshteinAtLeast80(qSurname, qSurnameMask, entry.Surname, entry.SurnameMask))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsFuzzyArtistTokenMatch(string a, string b)
    {
        if (a.Length < 5 || b.Length < 5 || ContainsEastAsianScript(a) || ContainsEastAsianScript(b)) return false;

        double wholeSim = NormalizedLevenshteinSimilarity(a, b);
        if (wholeSim >= 0.80) return true;

        bool aHasSpace = a.Contains(' ', StringComparison.Ordinal);
        bool bHasSpace = b.Contains(' ', StringComparison.Ordinal);

        if (!aHasSpace && bHasSpace)
        {
            foreach (string w in b.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (w.Length >= 5 && NormalizedLevenshteinSimilarity(a, w) >= 0.80) return true;
            }
        }
        else if (aHasSpace && !bHasSpace)
        {
            foreach (string w in a.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (w.Length >= 5 && NormalizedLevenshteinSimilarity(b, w) >= 0.80) return true;
            }
        }
        else if (aHasSpace && bHasSpace)
        {
            int idxA = a.LastIndexOf(' ');
            int idxB = b.LastIndexOf(' ');
            string surA = a[(idxA + 1)..];
            string surB = b[(idxB + 1)..];
            if (surA.Length >= 7 && surB.Length >= 7 && NormalizedLevenshteinSimilarity(surA, surB) >= 0.80)
            {
                return true;
            }
        }

        return false;
    }

    internal static double NormalizedLevenshteinSimilarity(string a, string b)
    {
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 0.0;
        int maxDist = (int)Math.Floor(maxLen * 0.25) + 1;
        int dist = BoundedLevenshtein(a, b, maxDist);
        if (dist > maxDist) return 0.0;
        return 1.0 - (double)dist / maxLen;
    }

    internal static int BoundedLevenshtein(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int maxDist)
    {
        if (a.SequenceEqual(b)) return 0;
        if (maxDist < 0) return 1;
        if (Math.Abs(a.Length - b.Length) > maxDist) return maxDist + 1;

        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        if (a.Length < b.Length)
        {
            var tmp = a;
            a = b;
            b = tmp;
        }

        int m = b.Length;
        int[]? rentedPrev = null;
        int[]? rentedCurr = null;
        Span<int> prev = m < 256 ? stackalloc int[256] : (rentedPrev = new int[m + 1]);
        Span<int> curr = m < 256 ? stackalloc int[256] : (rentedCurr = new int[m + 1]);
        prev = prev[..(m + 1)];
        curr = curr[..(m + 1)];

        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            int rowMin = curr[0];
            char ca = a[i - 1];

            for (int j = 1; j <= m; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                int del = prev[j] + 1;
                int ins = curr[j - 1] + 1;
                int sub = prev[j - 1] + cost;
                int v = Math.Min(Math.Min(del, ins), sub);
                curr[j] = v;
                if (v < rowMin) rowMin = v;
            }

            if (rowMin > maxDist) return maxDist + 1;

            curr.CopyTo(prev);
        }

        return prev[m];
    }

    internal static double ComputeFuzzyTitleSimilarity(
        IReadOnlyList<string> seedVariants,
        StructuralMarkers fullSeedMarkers,
        IndexedTrack cand)
    {
        if (seedVariants.Count == 0) return 0.0;
        if (!AreStructurallyCompatible(fullSeedMarkers, cand.WorkAndTitleMarkers)) return 0.0;

        double bestSim = 0.0;
        for (int sIdx = 0; sIdx < seedVariants.Count; sIdx++)
        {
            string seedNorm = seedVariants[sIdx];
            if (string.IsNullOrEmpty(seedNorm) || IsGenericClassicalMovementLabel(seedNorm)) continue;

            string seedCompact = CompactText(seedNorm);
            bool minOk = ContainsEastAsianScript(seedCompact) ? seedCompact.Length >= 2 : seedCompact.Length >= 4;
            if (!minOk) continue;

            double variantWeight = sIdx == 0 ? 1.0 : 0.98;
            StructuralMarkers seedVariantMarkers = sIdx == 0 ? fullSeedMarkers : ExtractStructuralMarkers(seedNorm);
            string[]? seedWords = null;

            foreach (var variant in cand.TitleVariantInfos)
            {
                if (IsGenericClassicalMovementLabel(variant.Normalized)) continue;
                if (!AreStructurallyCompatible(seedVariantMarkers, variant.Markers)) continue;

                double localSim = 0.0;

                if (seedCompact.Length > 0 && string.Equals(seedCompact, variant.Compact, StringComparison.Ordinal))
                {
                    localSim = 0.98;
                }
                else
                {
                    localSim = Math.Max(localSim, ScoreLevenshteinTitlePair(seedNorm, variant.Normalized));
                    if (!string.Equals(seedCompact, seedNorm, StringComparison.Ordinal)
                        || !string.Equals(variant.Compact, variant.Normalized, StringComparison.Ordinal))
                    {
                        localSim = Math.Max(localSim, ScoreLevenshteinTitlePair(seedCompact, variant.Compact));
                    }

                    if (localSim < 0.95)
                    {
                        seedWords ??= seedNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        string[] candWords = variant.Normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                        string[] shorterTokens = seedWords.Length <= candWords.Length ? seedWords : candWords;
                        string[] longerTokens = seedWords.Length <= candWords.Length ? candWords : seedWords;
                        string shorterStr = seedWords.Length <= candWords.Length ? seedNorm : variant.Normalized;
                        string longerStr = seedWords.Length <= candWords.Length ? variant.Normalized : seedNorm;
                        StructuralMarkers shorterMarkers = seedWords.Length <= candWords.Length ? seedVariantMarkers : variant.Markers;

                        if (shorterTokens.Length >= 2 && Math.Min(seedNorm.Length, variant.Normalized.Length) >= 6)
                        {
                            int matched = CountFuzzyMatchedTokens(shorterTokens, longerTokens);
                            double recall = (double)matched / shorterTokens.Length;
                            int unionCount = shorterTokens.Length + longerTokens.Length - matched;
                            double jaccard = unionCount > 0 ? (double)matched / unionCount : 0.0;

                            if ((recall >= 0.80 && jaccard >= 0.55)
                                || (shorterMarkers.Numbers.Count >= 1 && shorterTokens.Length >= 4 && recall >= 1.0 && jaccard >= 0.40))
                            {
                                localSim = Math.Max(localSim, 0.78 + 0.16 * jaccard);
                            }
                        }

                        if (localSim < 0.82)
                        {
                            if (ContainsEastAsianScript(shorterStr)
                                && shorterStr.Length >= 2
                                && longerStr.StartsWith(shorterStr + " ", StringComparison.Ordinal))
                            {
                                localSim = Math.Max(localSim, 0.82);
                            }
                            else if (!ContainsEastAsianScript(shorterStr)
                                     && sIdx == 0
                                     && variant.Tier >= 985
                                     && shorterStr.Length >= 6
                                     && !IsGenericClassicalMovementLabel(shorterStr)
                                     && longerStr.StartsWith(shorterStr + " ", StringComparison.Ordinal))
                            {
                                localSim = Math.Max(localSim, 0.82);
                            }
                            else if (!ContainsEastAsianScript(shorterStr)
                                     && sIdx == 0
                                     && variant.Tier >= 985
                                     && shorterStr.Length >= 8
                                     && shorterTokens.Length >= 2
                                     && !IsGenericClassicalMovementLabel(shorterStr)
                                     && (double)shorterStr.Length / longerStr.Length >= 0.45
                                     && longerStr.EndsWith(" " + shorterStr, StringComparison.Ordinal))
                            {
                                localSim = Math.Max(localSim, 0.82);
                            }
                        }

                        string shorterCompact = seedCompact.Length <= variant.Compact.Length ? seedCompact : variant.Compact;
                        string longerCompact = seedCompact.Length <= variant.Compact.Length ? variant.Compact : seedCompact;
                        if (ContainsEastAsianScript(shorterCompact)
                            && shorterCompact.Length >= 3
                            && longerCompact.Length > shorterCompact.Length
                            && longerCompact.StartsWith(shorterCompact, StringComparison.Ordinal)
                            && (double)shorterCompact.Length / longerCompact.Length >= 0.45)
                        {
                            localSim = Math.Max(localSim, 0.82);
                        }

                        if (localSim < 0.95)
                        {
                            localSim = Math.Max(localSim, ScoreHanziToPinyinMatch(seedNorm, seedCompact, variant.Normalized, variant.Compact));
                        }
                    }
                }

                if (localSim > 0.0)
                {
                    bestSim = Math.Max(bestSim, localSim * variantWeight);
                }
            }
        }

        return bestSim;
    }

    private static double ScoreHanziToPinyinMatch(
        string seedNorm,
        string seedCompact,
        string candNorm,
        string candCompact)
    {
        bool seedHanzi = HanziPinyinConverter.ContainsHanzi(seedNorm) && !ContainsKanaOrHangul(seedNorm);
        bool candHanzi = HanziPinyinConverter.ContainsHanzi(candNorm) && !ContainsKanaOrHangul(candNorm);
        if (seedHanzi == candHanzi) return 0.0;

        string hanziNorm = seedHanzi ? seedNorm : candNorm;
        string hanziCompact = seedHanzi ? seedCompact : candCompact;
        string latinCompact = seedHanzi ? candCompact : seedCompact;

        if (hanziCompact.Length < 2 || latinCompact.Length < 4 || !HanziPinyinConverter.IsPureAsciiAlphaNum(latinCompact))
        {
            return 0.0;
        }

        var variants = HanziPinyinConverter.ToCompactPinyinVariants(hanziNorm);
        for (int i = 0; i < variants.Count; i++)
        {
            if (string.Equals(variants[i], latinCompact, StringComparison.Ordinal))
            {
                return 0.96;
            }
        }
        return 0.0;
    }

    private static bool ContainsKanaOrHangul(string s)
    {
        foreach (char c in s)
        {
            if ((c >= '\u3040' && c <= '\u30FF')
                || (c >= '\u31F0' && c <= '\u31FF')
                || (c >= '\uAC00' && c <= '\uD7AF')
                || (c >= '\u1100' && c <= '\u11FF')
                || (c >= '\u3130' && c <= '\u318F'))
            {
                return true;
            }
        }
        return false;
    }

    private static double ScoreLevenshteinTitlePair(string a, string b)
    {
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0) return 0.0;

        bool isEastAsian = ContainsEastAsianScript(a) || ContainsEastAsianScript(b);
        if (isEastAsian)
        {
            int minLen = (ContainsKanaOrHangul(a) || ContainsKanaOrHangul(b)) ? 8 : 4;
            if (maxLen < minLen) return 0.0;
            int dist = BoundedLevenshtein(a, b, 1);
            if (dist != 1 || HasConflictingCjkNumeralDiff(a, b)) return 0.0;
            return 1.0 - (double)dist / maxLen;
        }
        else
        {
            if (maxLen < 6) return 0.0;
            int allowed = maxLen >= 10 ? (int)Math.Floor(maxLen * 0.20) : 1;
            int dist = BoundedLevenshtein(a, b, allowed);
            if (dist > allowed) return 0.0;
            double sim = 1.0 - (double)dist / maxLen;
            bool passes = (maxLen >= 6 && sim >= 0.83) || (maxLen >= 10 && sim >= 0.80);
            return passes ? sim : 0.0;
        }
    }

    private static bool HasConflictingCjkNumeralDiff(string a, string b)
    {
        int prefix = 0;
        int minLen = Math.Min(a.Length, b.Length);
        while (prefix < minLen && a[prefix] == b[prefix]) prefix++;

        int suffix = 0;
        while (suffix < minLen - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix]) suffix++;

        for (int i = prefix; i < a.Length - suffix; i++)
        {
            if (IsCjkNumeralChar(a[i])) return true;
        }
        for (int j = prefix; j < b.Length - suffix; j++)
        {
            if (IsCjkNumeralChar(b[j])) return true;
        }
        return false;
    }

    private static int CountFuzzyMatchedTokens(string[] shorterTokens, string[] longerTokens)
    {
        bool[] used = new bool[longerTokens.Length];
        bool[] shorterMatched = new bool[shorterTokens.Length];
        int matched = 0;

        for (int i = 0; i < shorterTokens.Length; i++)
        {
            string st = shorterTokens[i];
            for (int j = 0; j < longerTokens.Length; j++)
            {
                if (!used[j] && string.Equals(st, longerTokens[j], StringComparison.Ordinal))
                {
                    used[j] = true;
                    shorterMatched[i] = true;
                    matched++;
                    break;
                }
            }
        }

        for (int i = 0; i < shorterTokens.Length; i++)
        {
            if (shorterMatched[i]) continue;
            string st = shorterTokens[i];
            if (st.Length < 6 || ContainsEastAsianScript(st)) continue;

            for (int j = 0; j < longerTokens.Length; j++)
            {
                if (!used[j] && longerTokens[j].Length >= 6 && !ContainsEastAsianScript(longerTokens[j])
                    && BoundedLevenshtein(st, longerTokens[j], 1) <= 1)
                {
                    used[j] = true;
                    matched++;
                    break;
                }
            }
        }

        return matched;
    }

    internal static string NormalizeAlbum(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string preNorm = PreNormalizeUnicode(raw);
        string stripped = AlbumEditionParenRegex().Replace(preNorm, " ");
        stripped = AlbumEditionDashRegex().Replace(stripped, "");
        string norm = NormalizePreNormalizedTokenText(stripped);
        return string.IsNullOrEmpty(norm) ? NormalizePreNormalizedTokenText(preNorm) : norm;
    }

    internal static int ScoreAlbumMatch(string seedAlbumNorm, string candAlbumNorm)
    {
        if (string.IsNullOrEmpty(seedAlbumNorm) || string.IsNullOrEmpty(candAlbumNorm)) return 0;
        if (string.Equals(seedAlbumNorm, candAlbumNorm, StringComparison.Ordinal)) return 4;

        string shorter = seedAlbumNorm.Length <= candAlbumNorm.Length ? seedAlbumNorm : candAlbumNorm;
        string longer = seedAlbumNorm.Length <= candAlbumNorm.Length ? candAlbumNorm : seedAlbumNorm;

        bool minContainLen = ContainsEastAsianScript(shorter) ? shorter.Length >= 2 : shorter.Length >= 4;
        if (minContainLen && IsWholeWordContainment(shorter, longer)) return 2;

        var sw = seedAlbumNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var cw = candAlbumNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (sw.Count > 0 && cw.Count > 0)
        {
            int inter = sw.Count(cw.Contains);
            int union = sw.Count + cw.Count - inter;
            if (union > 0 && (double)inter / union >= 0.65) return 2;
        }

        return 0;
    }

    internal static int ScoreDurationProximity(int seedDurationMs, int candDurationMs)
    {
        if (seedDurationMs <= 0 || candDurationMs <= 0) return 0;
        int diff = Math.Abs(seedDurationMs - candDurationMs);
        if (diff <= 3_000) return 3;
        if (diff <= 10_000) return 2;
        if (diff <= 25_000) return 1;
        if (diff > 60_000) return -1;
        return 0;
    }

    internal static int GetLosslessTier(string? relPath, string? fullPath)
    {
        string? ext = Path.GetExtension(!string.IsNullOrWhiteSpace(relPath) ? relPath : fullPath);
        if (string.IsNullOrEmpty(ext)) return 0;

        return ext.ToLowerInvariant() switch
        {
            ".flac" or ".wav" or ".aiff" or ".alac" or ".ape" or ".wv" or ".tak" or ".dsf" or ".dff" => 2,
            ".m4a" or ".mp4" => 1,
            _ => 0,
        };
    }

    internal static CandidateRank ComputeCandidateRank(
        int titleScore,
        int artistScore,
        bool seedIsLive,
        string seedAlbumNorm,
        int seedDurationMs,
        IndexedTrack cand)
    {
        int liveMatch = seedIsLive == cand.IsLive ? 2 : 0;
        int albumScore = ScoreAlbumMatch(seedAlbumNorm, cand.NormalizedAlbum);
        int durationScore = ScoreDurationProximity(seedDurationMs, cand.Track.DurationMs);
        return new CandidateRank(
            TitleScore: titleScore,
            ArtistScore: artistScore,
            LiveMatchScore: liveMatch,
            AlbumScore: albumScore,
            DurationScore: durationScore,
            LosslessTier: cand.LosslessTier,
            SampleRateHz: cand.Track.SampleRateHz,
            OriginalIndex: cand.OriginalIndex
        );
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"第[一二三四五六七八九十零百千]+")]
    private static partial Regex CjkOrdinalRegex();

    [GeneratedRegex(@"\b(?:remix(?:es|ed)?|rework|bootleg|club\s+mix|dub\s+mix|extended\s+mix|vip\s+mix)\b")]
    private static partial Regex RemixQualifierRegex();

    [GeneratedRegex(@"\b(?:instrumental|off\s+vocal|minus\s+one)\b")]
    private static partial Regex InstrumentalQualifierRegex();

    [GeneratedRegex(@"\b(?:karaoke|ktv)\b")]
    private static partial Regex KaraokeQualifierRegex();

    [GeneratedRegex(@"\b(?:acoustic|unplugged)\b")]
    private static partial Regex AcousticQualifierRegex();

    [GeneratedRegex(@"\b(?:a\s*capp?ell?a)\b")]
    private static partial Regex AcapellaQualifierRegex();

    [GeneratedRegex(@"\b(?:demo)\b")]
    private static partial Regex DemoQualifierRegex();

    [GeneratedRegex(@"\b(?:cover)\b")]
    private static partial Regex CoverQualifierRegex();

    [GeneratedRegex(@"\b(?:sped\s+up|speed\s+up|slowed(?:\s*\+?\s*reverb)?|nightcore)\b")]
    private static partial Regex SpeedModQualifierRegex();

    [GeneratedRegex(@"(?<![a-z])live(?![a-z])")]
    private static partial Regex LiveQualifierRegex();

    [GeneratedRegex(@"(?:\bin\s+concert\b|\bunplugged\b)")]
    private static partial Regex AlbumLiveExtraRegex();

    [GeneratedRegex(@"\b(?:soundtrack|score|ost|film)\b")]
    private static partial Regex SoundtrackGenreRegex();

    [GeneratedRegex(@"\b(?:op|bwv|kv|hob|rv|woo|twv|hwv|sz|wwv)\.?\s*\d+")]
    private static partial Regex ClassicalCatalogueRegex();

    [GeneratedRegex(@"[\(\[【]\s*[^\)\]】]*(?:deluxe|remaster(?:ed)?|expanded|special|anniversary|collector|bonus\s+track|standard|explicit|clean|edition|豪华版|精选辑|精选集|重制版|重置版|典藏版|纪念版|周年版)[^\)\]】]*[\)\]】]")]
    private static partial Regex AlbumEditionParenRegex();

    [GeneratedRegex(@"(?:\s+[-–—]\s+(?:deluxe(?:\s+edition)?|expanded(?:\s+edition)?|special(?:\s+edition)?|remaster(?:ed)?(?:\s+\d{4})?|single|ep|豪华版|精选辑|重制版))+$")]
    private static partial Regex AlbumEditionDashRegex();

    internal static IReadOnlyList<string> ExtractTruncatedArtistPrefixes(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)
            || (!rawArtist.Contains("...", StringComparison.Ordinal) && !rawArtist.Contains('…')))
        {
            return [];
        }

        string working = PreNormalizeUnicode(rawArtist);
        if (string.IsNullOrEmpty(working)) return [];

        string[] parts = ArtistSplitRegex().Split(working);
        var prefixes = new List<string>();
        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (!trimmed.EndsWith("...", StringComparison.Ordinal) && !trimmed.EndsWith('…'))
            {
                continue;
            }

            string noDots = trimmed.TrimEnd('.', '…', ' ');
            string norm = NormalizePreNormalizedTokenText(noDots);
            if (string.IsNullOrEmpty(norm) || PlaceholderArtists.Contains(norm)) continue;

            if (IsAcceptableTruncatedPrefix(norm))
            {
                if (!prefixes.Contains(norm, StringComparer.Ordinal))
                {
                    prefixes.Add(norm);
                }
            }

            if (norm.StartsWith("the ", StringComparison.Ordinal))
            {
                string withoutThe = norm[4..].Trim();
                if (IsAcceptableTruncatedPrefix(withoutThe) && !prefixes.Contains(withoutThe, StringComparer.Ordinal))
                {
                    prefixes.Add(withoutThe);
                }
            }
        }

        return prefixes;
    }

    private static bool IsAcceptableTruncatedPrefix(string norm)
    {
        if (string.IsNullOrEmpty(norm) || CreditStopWords.Contains(norm)) return false;
        if (ContainsEastAsianScript(norm))
        {
            return norm.Length >= 2;
        }

        if (norm.Length >= 8)
        {
            string[] words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words.Any(w => w.Length >= 4 && !CreditStopWords.Contains(w));
        }

        string[] parts = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0].Length >= 4 && !CreditStopWords.Contains(parts[0]) && parts[^1].Length >= 3;
    }

    internal static bool MatchesTruncatedPrefix(string prefix, string candToken)
    {
        if (string.IsNullOrEmpty(prefix) || string.IsNullOrEmpty(candToken)) return false;
        if (candToken.StartsWith(prefix, StringComparison.Ordinal)) return true;
        if (candToken.StartsWith("the ", StringComparison.Ordinal) && candToken.AsSpan(4).StartsWith(prefix, StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    internal sealed class ClassicalSignature
    {
        public bool IsRecomposedOrAfter { get; init; }
        public HashSet<string> Composers { get; } = new(StringComparer.Ordinal);
        public HashSet<string> StrongCatalogues { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OpusNumbers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> OpSubNumbers { get; } = new(StringComparer.Ordinal);
        public HashSet<string> IconicWorkKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Forms { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Acts { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Seasons { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Sections { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TonalKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Tempos { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DistinctiveWords { get; } = new(StringComparer.Ordinal);
        public int? WorkOrdinal { get; init; }
        public int? MovementOrdinal { get; init; }
        public HashSet<string> IndexKeys { get; } = new(StringComparer.Ordinal);
    }

    private static readonly HashSet<string> DualPerformerComposerKeys = new(StringComparer.Ordinal)
    {
        "britten", "bernstein", "boulez", "previn", "barenboim", "ashkenazy", "poulenc"
    };

    private static readonly Dictionary<string, string> ClassicalComposerCanonicalMap = new(StringComparer.Ordinal)
    {
        ["johann sebastian bach"] = "bach_js",
        ["j s bach"] = "bach_js",
        ["js bach"] = "bach_js",
        ["bach"] = "bach",
        ["carl philipp emanuel bach"] = "bach_cpe",
        ["c p e bach"] = "bach_cpe",
        ["cpe bach"] = "bach_cpe",
        ["johann christian bach"] = "bach_jc",
        ["j c bach"] = "bach_jc",
        ["ludwig van beethoven"] = "beethoven",
        ["beethoven"] = "beethoven",
        ["wolfgang amadeus mozart"] = "mozart",
        ["mozart"] = "mozart",
        ["frederic chopin"] = "chopin",
        ["chopin"] = "chopin",
        ["johannes brahms"] = "brahms",
        ["brahms"] = "brahms",
        ["joseph haydn"] = "haydn",
        ["haydn"] = "haydn",
        ["franz schubert"] = "schubert",
        ["schubert"] = "schubert",
        ["robert schumann"] = "schumann",
        ["schumann"] = "schumann",
        ["franz liszt"] = "liszt",
        ["liszt"] = "liszt",
        ["claude debussy"] = "debussy",
        ["debussy"] = "debussy",
        ["maurice ravel"] = "ravel",
        ["ravel"] = "ravel",
        ["pyotr ilyich tchaikovsky"] = "tchaikovsky",
        ["peter iljitsch tschaikowsky"] = "tchaikovsky",
        ["tchaikovsky"] = "tchaikovsky",
        ["чайковский"] = "tchaikovsky",
        ["петр ильич чайковский"] = "tchaikovsky",
        ["sergei rachmaninoff"] = "rachmaninoff",
        ["sergei rachmaninov"] = "rachmaninoff",
        ["rachmaninoff"] = "rachmaninoff",
        ["rachmaninov"] = "rachmaninoff",
        ["antonio vivaldi"] = "vivaldi",
        ["vivaldi"] = "vivaldi",
        ["gustav mahler"] = "mahler",
        ["mahler"] = "mahler",
        ["antonin dvorak"] = "dvorak",
        ["dvorak"] = "dvorak",
        ["dmitri shostakovich"] = "shostakovich",
        ["shostakovich"] = "shostakovich",
        ["sergei prokofiev"] = "prokofiev",
        ["sergei prokofieff"] = "prokofiev",
        ["prokofiev"] = "prokofiev",
        ["igor stravinsky"] = "stravinsky",
        ["stravinsky"] = "stravinsky",
        ["felix mendelssohn"] = "mendelssohn",
        ["mendelssohn"] = "mendelssohn",
        ["george frideric handel"] = "handel",
        ["georg friedrich handel"] = "handel",
        ["handel"] = "handel",
        ["richard wagner"] = "wagner",
        ["wagner"] = "wagner",
        ["giuseppe verdi"] = "verdi",
        ["verdi"] = "verdi",
        ["giacomo puccini"] = "puccini",
        ["puccini"] = "puccini",
        ["georges bizet"] = "bizet",
        ["bizet"] = "bizet",
        ["edouard lalo"] = "lalo",
        ["lalo"] = "lalo",
        ["camille saint saens"] = "saint_saens",
        ["saint saens"] = "saint_saens",
        ["jean sibelius"] = "sibelius",
        ["sibelius"] = "sibelius",
        ["edward elgar"] = "elgar",
        ["elgar"] = "elgar",
        ["edvard grieg"] = "grieg",
        ["grieg"] = "grieg",
        ["bela bartok"] = "bartok",
        ["bartok"] = "bartok",
        ["erik satie"] = "satie",
        ["satie"] = "satie",
        ["alexander scriabin"] = "scriabin",
        ["scriabin"] = "scriabin",
        ["nikolai rimsky korsakov"] = "rimsky_korsakov",
        ["rimsky korsakov"] = "rimsky_korsakov",
        ["modest mussorgsky"] = "mussorgsky",
        ["mussorgsky"] = "mussorgsky",
        ["alexander borodin"] = "borodin",
        ["borodin"] = "borodin",
        ["domenico scarlatti"] = "scarlatti",
        ["scarlatti"] = "scarlatti",
        ["pablo de sarasate"] = "sarasate",
        ["sarasate"] = "sarasate",
        ["niccolo paganini"] = "paganini",
        ["paganini"] = "paganini",
        ["richard strauss"] = "strauss_r",
        ["johann strauss"] = "strauss_j",
        ["johann strauss ii"] = "strauss_j",
        ["johann strauss i"] = "strauss_j",
        ["josef strauss"] = "strauss_j",
        ["aram khachaturian"] = "khachaturian",
        ["khachaturian"] = "khachaturian",
        ["gabriel faure"] = "faure",
        ["faure"] = "faure",
        ["gioachino rossini"] = "rossini",
        ["rossini"] = "rossini",
        ["pietro mascagni"] = "mascagni",
        ["mascagni"] = "mascagni",
        ["fritz kreisler"] = "kreisler",
        ["kreisler"] = "kreisler",
        ["bedrich smetana"] = "smetana",
        ["smetana"] = "smetana",
        ["jules massenet"] = "massenet",
        ["massenet"] = "massenet",
        ["francois couperin"] = "couperin",
        ["couperin"] = "couperin",
        ["joaquin rodrigo"] = "rodrigo",
        ["rodrigo"] = "rodrigo",
        ["enrique granados"] = "granados",
        ["granados"] = "granados",
        ["henryk mikolaj gorecki"] = "gorecki",
        ["gorecki"] = "gorecki",
        ["ralph vaughan williams"] = "vaughan_williams",
        ["vaughan williams"] = "vaughan_williams",
        ["gustav holst"] = "holst",
        ["holst"] = "holst",
        ["samuel barber"] = "barber",
        ["barber"] = "barber",
        ["carl orff"] = "orff",
        ["orff"] = "orff",
        ["ludovico einaudi"] = "einaudi",
        ["einaudi"] = "einaudi",
        ["john williams"] = "john_williams",
        ["joe hisaishi"] = "hisaishi",
        ["久石让"] = "hisaishi",
        ["久石譲"] = "hisaishi",
        ["giovanni pierluigi da palestrina"] = "palestrina",
        ["palestrina"] = "palestrina",
        ["arcangelo corelli"] = "corelli",
        ["corelli"] = "corelli",
        ["henry purcell"] = "purcell",
        ["purcell"] = "purcell",
        ["luigi boccherini"] = "boccherini",
        ["boccherini"] = "boccherini",
        ["georges enescu"] = "enescu",
        ["enescu"] = "enescu",
        ["ernest chausson"] = "chausson",
        ["chausson"] = "chausson",
        ["hector berlioz"] = "berlioz",
        ["berlioz"] = "berlioz",
        ["charles gounod"] = "gounod",
        ["gounod"] = "gounod",
        ["gaetano donizetti"] = "donizetti",
        ["donizetti"] = "donizetti",
        ["ruggero leoncavallo"] = "leoncavallo",
        ["leoncavallo"] = "leoncavallo",
        ["philip glass"] = "philip_glass",
        ["max richter"] = "max_richter",
        ["leo delibes"] = "delibes",
        ["delibes"] = "delibes",
        ["benjamin britten"] = "britten",
        ["britten"] = "britten",
        ["henryk wieniawski"] = "wieniawski",
        ["wieniawski"] = "wieniawski",
        ["eugene ysaye"] = "ysaye",
        ["ysaye"] = "ysaye",
        ["claudio monteverdi"] = "monteverdi",
        ["monteverdi"] = "monteverdi",
        ["aaron copland"] = "copland",
        ["copland"] = "copland",
        ["anton bruckner"] = "bruckner",
        ["bruckner"] = "bruckner",
        ["cesar franck"] = "franck",
        ["franck"] = "franck",
        ["jacques offenbach"] = "offenbach",
        ["offenbach"] = "offenbach",
        ["johann pachelbel"] = "pachelbel",
        ["pachelbel"] = "pachelbel",
        ["georg philipp telemann"] = "telemann",
        ["telemann"] = "telemann",
        ["jean philippe rameau"] = "rameau",
        ["rameau"] = "rameau",
        ["tomaso albinoni"] = "albinoni",
        ["albinoni"] = "albinoni",
        ["carl nielsen"] = "nielsen",
        ["nielsen"] = "nielsen",
        ["leos janacek"] = "janacek",
        ["janacek"] = "janacek",
        ["isaac albeniz"] = "albeniz",
        ["albeniz"] = "albeniz",
        ["ottorino respighi"] = "respighi",
        ["respighi"] = "respighi",
        ["francis poulenc"] = "poulenc",
        ["poulenc"] = "poulenc",
        ["paul hindemith"] = "hindemith",
        ["hindemith"] = "hindemith",
        ["arvo part"] = "part",
        ["part"] = "part",
        ["astor piazzolla"] = "piazzolla",
        ["piazzolla"] = "piazzolla",
        ["heitor villa lobos"] = "villa_lobos",
        ["villa lobos"] = "villa_lobos",
        ["carl maria von weber"] = "weber",
        ["weber"] = "weber",
        ["leonard bernstein"] = "bernstein",
        ["bernstein"] = "bernstein",
    };

    private static readonly HashSet<string> ClassicalTitleStopWords = new(StringComparer.Ordinal)
    {
        "in", "of", "the", "and", "for", "no", "nr", "op", "major", "minor", "flat", "sharp",
        "dur", "moll", "en", "de", "la", "le", "les", "du", "des", "di", "da", "il", "et", "a", "e",
        "symphony", "concerto", "sonata", "piano", "violin", "cello", "string", "strings",
        "quartet", "quintet", "trio", "suite", "orchestra", "orchestral", "act", "pt", "part",
        "live", "version", "arr", "transcr", "transc", "remastered", "from", "by", "solo",
        "allegro", "adagio", "andante", "presto", "largo", "lento", "moderato", "vivace",
        "allegretto", "sostenuto", "non", "troppo", "molto", "ma", "con", "brio", "moto",
        "assai", "cantabile", "maestoso", "giocoso", "grazioso", "poco", "quasi", "sehr",
        "langsam", "espressivo", "fuoco", "spirito", "menuet", "menuetto", "minuet", "rondo",
        "scherzo", "prelude", "preludio", "praeludium", "finale", "overture", "ouverture",
        "movement", "satz", "posth", "book", "livre", "keyboard", "unaccompanied", "great",
        "i", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x", "xi", "xii"
    };

    internal static ClassicalSignature ExtractClassicalSignature(
        string? title,
        string? workName = null,
        string? movementName = null,
        string? rawArtist = null,
        string? composersDisplay = null)
    {
        string rawTitle = title ?? "";
        string rawWork = workName ?? "";
        string rawMov = movementName ?? "";

        string preTitle = PreNormalizeUnicode(rawTitle);
        string preWork = PreNormalizeUnicode(rawWork);
        string preMov = PreNormalizeUnicode(rawMov);
        string preCombined = $"{preTitle} {preWork} {preMov}".Trim();

        bool isRecomposed = RecomposedOrInspiredRegex().IsMatch(preTitle);

        // Strip trailing "(After ...)" / "(Inspired by ...)" / "[After ...]" before extracting catalogues
        // so derivative tributes do not inherit the source composer's catalogue number.
        string outerPreTitle = AfterOrInspiredParenRegex().Replace(preTitle, " ");
        string outerCombined = $"{outerPreTitle} {preWork} {preMov}".Trim();
        bool hasKkCatalogue = KkCatalogueRegex().IsMatch(outerCombined);
        string canon = CanonicalizeClassicalText(outerCombined);
        string canonTitle = CanonicalizeClassicalText(outerPreTitle);
        string canonMov = CanonicalizeClassicalText(preMov);

        var sig = new ClassicalSignature
        {
            IsRecomposedOrAfter = isRecomposed,
            WorkOrdinal = ExtractClassicalWorkOrdinal(canon),
            MovementOrdinal = ExtractClassicalMovementOrdinal(canonTitle, canonMov, canon),
        };

        ExtractCanonicalComposers(rawArtist, composersDisplay, outerPreTitle, sig.Composers);
        ExtractClassicalCatalogues(canon, sig, hasKkCatalogue);
        ExtractClassicalForms(canon, sig.Forms);
        ExtractClassicalIconicWorks(canon, sig);
        ExtractClassicalSections(canonTitle, canonMov, canon, sig);
        ExtractClassicalTonalKeys(canon, sig.TonalKeys);
        ExtractClassicalTempos(canonTitle, canonMov, canon, sig.Tempos);
        InferImpliedComposers(sig, hasKkCatalogue);
        ExtractDistinctiveClassicalWords(canon, sig.DistinctiveWords);

        foreach (string c in sig.StrongCatalogues) sig.IndexKeys.Add(c);
        foreach (string op in sig.OpusNumbers) sig.IndexKeys.Add(op);
        foreach (string ik in sig.IconicWorkKeys) sig.IndexKeys.Add("icon:" + ik);

        return sig;
    }

    private static string CanonicalizeClassicalText(string preNorm)
    {
        if (string.IsNullOrWhiteSpace(preNorm)) return "";
        string s = preNorm;
        s = s.Replace("’", "'", StringComparison.Ordinal)
             .Replace("‘", "'", StringComparison.Ordinal)
             .Replace("“", "\"", StringComparison.Ordinal)
             .Replace("”", "\"", StringComparison.Ordinal)
             .Replace("‐", "-", StringComparison.Ordinal)
             .Replace("–", "-", StringComparison.Ordinal)
             .Replace("—", "-", StringComparison.Ordinal)
             .Replace('_', ' ');

        s = OpPosthRegex().Replace(s, "op ");
        s = KvCatalogueRegex().Replace(s, " k ");
        s = KkCatalogueRegex().Replace(s, " k ");
        s = Jb1CatalogueRegex().Replace(s, "jb1 ");

        // Multilingual work & movement phrases
        s = s.Replace("an der schonen blauen donau", "beautiful blue danube", StringComparison.Ordinal)
             .Replace("guillaume tell", "william tell", StringComparison.Ordinal)
             .Replace("wilhelm tell", "william tell", StringComparison.Ordinal)
             .Replace("der schwanensee", "swan lake", StringComparison.Ordinal)
             .Replace("schwanensee", "swan lake", StringComparison.Ordinal)
             .Replace("le lac des cygnes", "swan lake", StringComparison.Ordinal)
             .Replace("en la gruta del rey de la montana", "in the hall of the mountain king", StringComparison.Ordinal)
             .Replace("i dovregubbens hall", "in the hall of the mountain king", StringComparison.Ordinal)
             .Replace("in der halle des bergkonigs", "in the hall of the mountain king", StringComparison.Ordinal)
             .Replace("morgenstemning", "morning mood", StringComparison.Ordinal)
             .Replace("morgenstimmung", "morning mood", StringComparison.Ordinal)
             .Replace("la manana", "morning mood", StringComparison.Ordinal)
             .Replace("die moldau", "vltava", StringComparison.Ordinal)
             .Replace("moldau", "vltava", StringComparison.Ordinal)
             .Replace("la primavera", "spring", StringComparison.Ordinal)
             .Replace("l'estate", "summer", StringComparison.Ordinal)
             .Replace("l estate", "summer", StringComparison.Ordinal)
             .Replace("l'autunno", "autumn", StringComparison.Ordinal)
             .Replace("l autunno", "autumn", StringComparison.Ordinal)
             .Replace("l'inverno", "winter", StringComparison.Ordinal)
             .Replace("l inverno", "winter", StringComparison.Ordinal)
             .Replace("le carnaval des animaux", "carnival of the animals", StringComparison.Ordinal)
             .Replace("le cygne", "the swan", StringComparison.Ordinal)
             .Replace("radetzky-marsch", "radetzky march", StringComparison.Ordinal)
             .Replace("radetzky marsch", "radetzky march", StringComparison.Ordinal)
             .Replace("ciaccona", "chaconne", StringComparison.Ordinal)
             .Replace("jesus bleibet meine freude", "jesu joy of mans desiring", StringComparison.Ordinal)
             .Replace("trois melodies", "3 songs", StringComparison.Ordinal)
             .Replace("trois gymnopedies", "3 gymnopedies", StringComparison.Ordinal)
             .Replace("trois gnossiennes", "3 gnossiennes", StringComparison.Ordinal)
             .Replace("intermezzo sinfonico", "intermezzo", StringComparison.Ordinal)
             .Replace("fantaisie de concert sur des motifs de l opera carmen", "carmen fantasy", StringComparison.Ordinal)
             .Replace("fantaisie de concert sur des motifs de l'opera", "carmen fantasy", StringComparison.Ordinal);

        s = ClassicalWordCanonRegex().Replace(s, m => m.Value switch
        {
            "symphonie" or "sinfonie" => "symphony",
            "klaviersonate" => "piano sonata",
            "sonate" => "sonata",
            "violinkonzert" => "violin concerto",
            "klavierkonzert" => "piano concerto",
            "klarinettenkonzert" => "clarinet concerto",
            "cellosonate" => "cello sonata",
            "ouverture" => "overture",
            "praeludium" or "preludio" => "prelude",
            "menuetto" or "menuet" or "menuett" or "minueto" => "minuet",
            "corrente" => "courante",
            "valse" => "waltz",
            "danse" => "dance",
            _ => m.Value,
        });

        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    private static void ExtractCanonicalComposers(
        string? rawArtist,
        string? composersDisplay,
        string outerPreTitle,
        HashSet<string> target)
    {
        void ScanSource(string? source, bool allowDualPerformers)
        {
            if (string.IsNullOrWhiteSpace(source)) return;
            foreach (string token in ExtractArtistTokens(source))
            {
                if (ClassicalComposerCanonicalMap.TryGetValue(token, out string? canon))
                {
                    if (allowDualPerformers || !DualPerformerComposerKeys.Contains(canon))
                    {
                        target.Add(canon);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(composersDisplay))
        {
            ScanSource(composersDisplay, allowDualPerformers: true);
        }

        // Also inspect composer prefix in title (e.g. "Tchaikovsky: Symphony...", "Britten: Cello Sonata...")
        int colon = outerPreTitle.IndexOf(':');
        if (colon > 1 && colon <= 40)
        {
            string prefix = NormalizePreNormalizedTokenText(outerPreTitle[..colon]);
            if (ClassicalComposerCanonicalMap.TryGetValue(prefix, out string? titleCanon))
            {
                target.Add(titleCanon);
            }
        }

        // Scan rawArtist only when neither composersDisplay nor title prefix yielded a composer,
        // and exclude dual composer-performers (e.g. Britten accompanying Rostropovich on Schubert).
        if (target.Count == 0 && !string.IsNullOrWhiteSpace(rawArtist))
        {
            ScanSource(rawArtist, allowDualPerformers: false);
        }

        // Handle explicit J.S. Bach / C.P.E. Bach in rawArtist when composersDisplay is empty
        if (string.IsNullOrWhiteSpace(composersDisplay) && !string.IsNullOrWhiteSpace(rawArtist))
        {
            string preArt = PreNormalizeUnicode(rawArtist);
            if (preArt.Contains("c.p.e. bach", StringComparison.Ordinal) || preArt.Contains("cpe bach", StringComparison.Ordinal))
            {
                target.Add("bach_cpe");
                target.Remove("bach");
            }
            else if (preArt.Contains("j.s. bach", StringComparison.Ordinal) || preArt.Contains("johann sebastian bach", StringComparison.Ordinal))
            {
                target.Add("bach_js");
            }
        }
    }

    private static void ExtractClassicalCatalogues(string canon, ClassicalSignature sig, bool hasKkCatalogue)
    {
        foreach (Match m in BwvMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("bwv:" + m.Groups[1].Value);
        foreach (Match m in HwvMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("hwv:" + m.Groups[1].Value);
        foreach (Match m in WwvMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("wwv:" + m.Groups[1].Value);
        foreach (Match m in TwvMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("twv:" + m.Groups[1].Value);
        foreach (Match m in WooMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("woo:" + m.Groups[1].Value);
        foreach (Match m in Jb1MatchRegex().Matches(canon)) sig.StrongCatalogues.Add("jb1:" + m.Groups[1].Value);
        foreach (Match m in HobMatchRegex().Matches(canon))
        {
            string part = m.Groups[1].Value == "1" ? "i" : m.Groups[1].Value;
            sig.StrongCatalogues.Add($"hob:{part}:{m.Groups[2].Value}");
        }

        foreach (Match m in OpCatalogueRegex().Matches(canon))
        {
            string opNum = m.Groups[1].Value;
            string opKey = "op:" + opNum;
            sig.OpusNumbers.Add(opKey);
            string? subStr = m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Success ? m.Groups[3].Value
                : m.Groups[4].Success ? m.Groups[4].Value
                : null;
            if (subStr is not null && int.TryParse(subStr, out int subNum) && subNum > 0)
            {
                sig.OpSubNumbers[opKey] = subNum;
            }
        }

        if (hasKkCatalogue && sig.Composers.Count == 0)
        {
            sig.Composers.Add("scarlatti");
        }

        foreach (Match m in RvMatchRegex().Matches(canon)) sig.StrongCatalogues.Add("rv:" + m.Groups[1].Value);
        if (sig.Composers.Contains("vivaldi")
            || canon.Contains("four seasons", StringComparison.Ordinal)
            || (sig.OpusNumbers.Contains("op:8")
                && (canon.Contains("winter", StringComparison.Ordinal)
                    || canon.Contains("summer", StringComparison.Ordinal)
                    || canon.Contains("autumn", StringComparison.Ordinal)
                    || canon.Contains("spring", StringComparison.Ordinal))))
        {
            foreach (Match m in ShortRCatalogueRegex().Matches(canon))
            {
                sig.StrongCatalogues.Add("rv:" + m.Groups[1].Value);
            }
        }

        foreach (Match m in KCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("k:" + m.Groups[1].Value);
        foreach (Match m in DCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("d:" + m.Groups[1].Value);
        foreach (Match m in SCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("s:" + m.Groups[1].Value);
        foreach (Match m in LCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("l:" + m.Groups[1].Value);
        foreach (Match m in MCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("m:" + m.Groups[1].Value);
        foreach (Match m in ZCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("z:" + m.Groups[1].Value);
        foreach (Match m in GCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("g:" + m.Groups[1].Value);
        foreach (Match m in HCatalogueRegex().Matches(canon)) sig.StrongCatalogues.Add("h:" + m.Groups[1].Value);
    }

    private static void ExtractClassicalForms(string canon, HashSet<string> forms)
    {
        if (canon.Contains("violin concerto", StringComparison.Ordinal) || canon.Contains("concerto for violin", StringComparison.Ordinal)) forms.Add("violin_concerto");
        else if (canon.Contains("piano concerto", StringComparison.Ordinal) || canon.Contains("concerto for piano", StringComparison.Ordinal)) forms.Add("piano_concerto");
        else if (canon.Contains("clarinet concerto", StringComparison.Ordinal) || canon.Contains("concerto for clarinet", StringComparison.Ordinal)) forms.Add("clarinet_concerto");
        else if (canon.Contains("cello concerto", StringComparison.Ordinal) || canon.Contains("concerto for cello", StringComparison.Ordinal)) forms.Add("cello_concerto");
        else if (canon.Contains("oboe concerto", StringComparison.Ordinal) || canon.Contains("concerto for oboe", StringComparison.Ordinal)) forms.Add("oboe_concerto");
        else if (canon.Contains("brandenburg concerto", StringComparison.Ordinal)) forms.Add("brandenburg_concerto");
        else if (canon.Contains("concerto grosso", StringComparison.Ordinal)) forms.Add("concerto_grosso");
        else if (canon.Contains("concerto", StringComparison.Ordinal)) forms.Add("concerto");

        if (canon.Contains("piano sonata", StringComparison.Ordinal) || canon.Contains("sonata for piano", StringComparison.Ordinal)) forms.Add("piano_sonata");
        else if (canon.Contains("keyboard sonata", StringComparison.Ordinal)) forms.Add("piano_sonata");
        else if (canon.Contains("violin sonata", StringComparison.Ordinal)) forms.Add("violin_sonata");
        else if (canon.Contains("cello sonata", StringComparison.Ordinal)) forms.Add("cello_sonata");
        else if (canon.Contains("sonata", StringComparison.Ordinal)) forms.Add("sonata");

        if (canon.Contains("string quartet", StringComparison.Ordinal)) forms.Add("string_quartet");
        if (canon.Contains("string quintet", StringComparison.Ordinal)) forms.Add("string_quintet");
        if (canon.Contains("piano quartet", StringComparison.Ordinal)) forms.Add("piano_quartet");
        if (canon.Contains("piano trio", StringComparison.Ordinal)) forms.Add("piano_trio");
        if (canon.Contains("symphony", StringComparison.Ordinal)) forms.Add("symphony");
        if (canon.Contains("nocturne", StringComparison.Ordinal)) forms.Add("nocturne");
        if (canon.Contains("etude", StringComparison.Ordinal)) forms.Add("etude");
        if (canon.Contains("mazurka", StringComparison.Ordinal)) forms.Add("mazurka");
        if (canon.Contains("impromptu", StringComparison.Ordinal)) forms.Add("impromptu");
        if (canon.Contains("partita", StringComparison.Ordinal)) forms.Add("partita");
        if (canon.Contains("cello suite", StringComparison.Ordinal) || canon.Contains("violoncello", StringComparison.Ordinal)) forms.Add("cello_suite");
        if (canon.Contains("orchestral suite", StringComparison.Ordinal)) forms.Add("orchestral_suite");
        if (canon.Contains("english suite", StringComparison.Ordinal)) forms.Add("english_suite");
        if (canon.Contains("requiem", StringComparison.Ordinal)) forms.Add("requiem");
        if (canon.Contains("cantata", StringComparison.Ordinal)) forms.Add("cantata");
        if (canon.Contains("mitridate", StringComparison.Ordinal) || canon.Contains("turandot", StringComparison.Ordinal) || canon.Contains("tosca", StringComparison.Ordinal) || canon.Contains("carmen", StringComparison.Ordinal) || canon.Contains("boheme", StringComparison.Ordinal) || canon.Contains("figaro", StringComparison.Ordinal) || canon.Contains("don giovanni", StringComparison.Ordinal) || canon.Contains("rusalka", StringComparison.Ordinal)) forms.Add("opera");
    }

    private static void ExtractClassicalIconicWorks(string canon, ClassicalSignature sig)
    {
        void AddIf(bool cond, string key) { if (cond) sig.IconicWorkKeys.Add(key); }

        AddIf(canon.Contains("blue danube", StringComparison.Ordinal), "blue_danube");
        AddIf(canon.Contains("william tell", StringComparison.Ordinal), "william_tell");
        AddIf(canon.Contains("swan lake", StringComparison.Ordinal), "swan_lake");
        AddIf(canon.Contains("nutcracker", StringComparison.Ordinal), "nutcracker");
        AddIf(canon.Contains("cavalleria rusticana", StringComparison.Ordinal), "cavalleria_rusticana");
        AddIf(canon.Contains("zadok the priest", StringComparison.Ordinal), "zadok_the_priest");
        AddIf(canon.Contains("liebesfreud", StringComparison.Ordinal), "liebesfreud");
        AddIf(canon.Contains("concierto de aranjuez", StringComparison.Ordinal), "concierto_de_aranjuez");
        if (canon.Contains("neue pizzicato", StringComparison.Ordinal) || canon.Contains("new pizzicato", StringComparison.Ordinal) || sig.OpusNumbers.Contains("op:449"))
        {
            sig.IconicWorkKeys.Add("neue_pizzicato_polka");
        }
        else if (canon.Contains("pizzicato polka", StringComparison.Ordinal) || canon.Contains("pizzicato-polka", StringComparison.Ordinal))
        {
            sig.IconicWorkKeys.Add("pizzicato_polka");
        }
        AddIf(canon.Contains("radetzky march", StringComparison.Ordinal), "radetzky_march");
        AddIf(canon.Contains("lark ascending", StringComparison.Ordinal), "lark_ascending");
        AddIf(canon.Contains("gymnopedie", StringComparison.Ordinal), "gymnopedie");
        AddIf(canon.Contains("carnival of the animals", StringComparison.Ordinal), "carnival_of_animals");
        AddIf(canon.Contains("symphonie de psaumes", StringComparison.Ordinal) || canon.Contains("symphony of psalms", StringComparison.Ordinal), "symphony_of_psalms");
        AddIf(canon.Contains("turandot", StringComparison.Ordinal) || canon.Contains("nessun dorma", StringComparison.Ordinal), "turandot");
        AddIf(canon.Contains("tosca", StringComparison.Ordinal) || canon.Contains("e lucevan le stelle", StringComparison.Ordinal), "tosca");
        AddIf(canon.Contains("pecheurs de perles", StringComparison.Ordinal) || canon.Contains("je crois entendre", StringComparison.Ordinal), "pecheurs_perles");
        AddIf(canon.Contains("thais", StringComparison.Ordinal) && canon.Contains("meditation", StringComparison.Ordinal), "thais_meditation");
        AddIf(canon.Contains("peer gynt", StringComparison.Ordinal) || canon.Contains("mountain king", StringComparison.Ordinal), "peer_gynt");
        AddIf(canon.Contains("enigma", StringComparison.Ordinal) && canon.Contains("nimrod", StringComparison.Ordinal), "enigma_nimrod");
        AddIf(canon.Contains("romeo and juliet", StringComparison.Ordinal), "romeo_juliet");
        AddIf(canon.Contains("ma vlast", StringComparison.Ordinal) || canon.Contains("vltava", StringComparison.Ordinal), "ma_vlast");
        AddIf(canon.Contains("carmen fantasy", StringComparison.Ordinal), "carmen_fantasy");
        AddIf(canon.Contains("sorrowful songs", StringComparison.Ordinal) || (sig.Composers.Contains("gorecki") && Regex.IsMatch(canon, @"\bsymphony\s+no\.?\s*3\b")), "sorrowful_songs");
        AddIf(canon.Contains("pieces de clavecin", StringComparison.Ordinal) && canon.Contains("tic-toc-choc", StringComparison.Ordinal), "tic_toc_choc");
        AddIf(canon.Contains("jeux d'eau", StringComparison.Ordinal) || canon.Contains("jeux deau", StringComparison.Ordinal), "jeux_deau");
        AddIf(canon.Contains("danzas espanolas", StringComparison.Ordinal) || canon.Contains("danza espanola", StringComparison.Ordinal), "danzas_espanolas");
        AddIf(canon.Contains("messiah", StringComparison.Ordinal), "messiah");
        AddIf(canon.Contains("scheherazade", StringComparison.Ordinal), "scheherazade");
        AddIf(canon.Contains("also sprach zarathustra", StringComparison.Ordinal), "zarathustra");
        AddIf(canon.Contains("the planets", StringComparison.Ordinal), "the_planets");
        AddIf(canon.Contains("four seasons", StringComparison.Ordinal)
            || sig.StrongCatalogues.Any(k => k is "rv:269" or "rv:315" or "rv:293" or "rv:297")
            || (sig.OpusNumbers.Contains("op:8")
                && (canon.Contains("spring", StringComparison.Ordinal)
                    || canon.Contains("summer", StringComparison.Ordinal)
                    || canon.Contains("autumn", StringComparison.Ordinal)
                    || canon.Contains("winter", StringComparison.Ordinal))), "four_seasons");
        AddIf(canon.Contains("clair de lune", StringComparison.Ordinal), "clair_de_lune");
        AddIf(canon.Contains("la campanella", StringComparison.Ordinal), "la_campanella");
        AddIf(canon.Contains("pavane pour une infante defunte", StringComparison.Ordinal), "pavane_infante");
        AddIf(canon.Contains("winterreise", StringComparison.Ordinal), "winterreise");
        AddIf(canon.Contains("goldberg", StringComparison.Ordinal), "goldberg_variations");
        AddIf(canon.Contains("well-tempered clavier", StringComparison.Ordinal) || canon.Contains("well tempered clavier", StringComparison.Ordinal), "wtc");
        AddIf(canon.Contains("imperial march", StringComparison.Ordinal), "imperial_march");
        AddIf(canon.Contains("merry-go-round", StringComparison.Ordinal) || canon.Contains("merry go round", StringComparison.Ordinal), "merry_go_round");
        AddIf(canon.Contains("le onde", StringComparison.Ordinal), "le_onde");
        AddIf(canon.Contains("adagio for strings", StringComparison.Ordinal), "adagio_for_strings");
        AddIf(canon.Contains("bolero", StringComparison.Ordinal) && !canon.Contains("tempo di bolero", StringComparison.Ordinal), "bolero");
        AddIf(canon.Contains("ave maria", StringComparison.Ordinal) && sig.Composers.Contains("gounod"), "bach_gounod_ave_maria");
        AddIf(canon.Contains("apres un reve", StringComparison.Ordinal), "apres_un_reve");
        AddIf(canon.Contains("wiegenlied", StringComparison.Ordinal) || (sig.Composers.Contains("brahms") && canon.Contains("lullaby", StringComparison.Ordinal)), "brahms_wiegenlied");
        AddIf(canon.Contains("vocalise", StringComparison.Ordinal) && sig.Composers.Contains("rachmaninoff"), "rach_vocalise");
        AddIf(canon.Contains("caprices", StringComparison.Ordinal) && canon.Contains("24", StringComparison.Ordinal), "paganini_caprice_24");
        AddIf(Regex.IsMatch(canon, @"\bsymphony\s+no\.?\s*5\b") && canon.Contains("adagietto", StringComparison.Ordinal), "mahler_sym_5_adagietto");
    }

    private static void ExtractClassicalSections(
        string canonTitle,
        string canonMov,
        string canon,
        ClassicalSignature sig)
    {
        // Terminal segment after last ':' or '-' helps disambiguate "Prelude & Fugue ... : Fugue" vs ": Prelude"
        string terminalSource = !string.IsNullOrEmpty(canonMov) ? canonMov : canonTitle;
        int lastColon = terminalSource.LastIndexOf(':');
        string terminal = lastColon >= 0 && lastColon + 1 < terminalSource.Length
            ? terminalSource[(lastColon + 1)..]
            : terminalSource;

        if (terminal.Contains("aria da capo", StringComparison.Ordinal)) sig.Sections.Add("aria_da_capo");
        else if (Regex.IsMatch(terminal, @"\baria\b")) sig.Sections.Add("aria");

        if (Regex.IsMatch(terminal, @"\bprelude\b")) sig.Sections.Add("prelude");
        if (Regex.IsMatch(terminal, @"\bfugue\b")) sig.Sections.Add("fugue");
        if (Regex.IsMatch(terminal, @"\ballemande\b")) sig.Sections.Add("allemande");
        if (Regex.IsMatch(terminal, @"\bcourante\b")) sig.Sections.Add("courante");
        if (Regex.IsMatch(terminal, @"\bbourree(?:s)?\b")) sig.Sections.Add("bourree");
        if (Regex.IsMatch(terminal, @"\bgavotte(?:s)?\b")) sig.Sections.Add("gavotte");
        if (Regex.IsMatch(terminal, @"\bloure\b")) sig.Sections.Add("loure");
        if (Regex.IsMatch(terminal, @"\bminuet(?:s)?\b")) sig.Sections.Add("minuet");
        if (Regex.IsMatch(terminal, @"\bbadinerie\b")) sig.Sections.Add("badinerie");
        if (Regex.IsMatch(terminal, @"\bpassepied\b")) sig.Sections.Add("passepied");
        if (Regex.IsMatch(terminal, @"\bpolonaise\b")) sig.Sections.Add("polonaise");
        if (Regex.IsMatch(terminal, @"\btema\b")) sig.Sections.Add("tema");
        if (Regex.IsMatch(terminal, @"\bvariatio\b|\bvariation\s+(?:[ivx]+|\d{1,2})\b")) sig.Sections.Add("variatio");

        if (canon.Contains("trio sonata", StringComparison.Ordinal)) sig.Sections.Add("trio_sonata");
        if (canon.Contains("ricercar", StringComparison.Ordinal)) sig.Sections.Add("ricercar");
        if (Regex.IsMatch(canon, @"\bcanon(?:s)?\b")) sig.Sections.Add("canon_piece");
        if (Regex.IsMatch(canon, @"\biii\.?\s+alla turca\b") || terminal.Contains("alla turca", StringComparison.Ordinal)) sig.Sections.Add("alla_turca");

        if (canon.Contains("overture", StringComparison.Ordinal) || canon.Contains("sinfonia", StringComparison.Ordinal)) sig.Sections.Add("overture");
        if (Regex.IsMatch(canon, @"\b(?:act|atto)\s+(?:i|1)\b")) sig.Acts.Add("act_1");
        if (Regex.IsMatch(canon, @"\b(?:act|atto)\s+(?:ii|2)\b")) sig.Acts.Add("act_2");
        if (Regex.IsMatch(canon, @"\b(?:act|atto)\s+(?:iii|3)\b")) sig.Acts.Add("act_3");
        if (Regex.IsMatch(canon, @"\b(?:act|atto)\s+(?:iv|4)\b")) sig.Acts.Add("act_4");

        if (canon.Contains("lacrimosa", StringComparison.Ordinal)) sig.Sections.Add("lacrimosa");
        if (canon.Contains("introit", StringComparison.Ordinal) || canon.Contains("introitus", StringComparison.Ordinal) || canon.Contains("requiem / kyrie", StringComparison.Ordinal)) sig.Sections.Add("introitus");
        if (canon.Contains("dies irae", StringComparison.Ordinal)) sig.Sections.Add("dies_irae");
        if (canon.Contains("pie jesu", StringComparison.Ordinal)) sig.Sections.Add("pie_jesu");
        if (canon.Contains("kyrie", StringComparison.Ordinal) && !canon.Contains("requiem / kyrie", StringComparison.Ordinal)) sig.Sections.Add("kyrie");
        if (canon.Contains("hallelujah", StringComparison.Ordinal)) sig.Sections.Add("hallelujah");
        if (canon.Contains("nimrod", StringComparison.Ordinal)) sig.Sections.Add("nimrod");
        if (canon.Contains("jupiter", StringComparison.Ordinal)) sig.Sections.Add("jupiter");
        if (canon.Contains("mars", StringComparison.Ordinal)) sig.Sections.Add("mars");
        if (canon.Contains("aquarium", StringComparison.Ordinal)) sig.Sections.Add("aquarium");
        if (canon.Contains("the swan", StringComparison.Ordinal) || (canon.Contains("swan", StringComparison.Ordinal) && canon.Contains("carnival", StringComparison.Ordinal))) sig.Sections.Add("the_swan");
        if (canon.Contains("vltava", StringComparison.Ordinal)) sig.Sections.Add("vltava");
        if (canon.Contains("morning", StringComparison.Ordinal) && canon.Contains("peer gynt", StringComparison.Ordinal)) sig.Sections.Add("morning");
        if (canon.Contains("anitra", StringComparison.Ordinal)) sig.Sections.Add("anitra");
        if (canon.Contains("mountain king", StringComparison.Ordinal)) sig.Sections.Add("mountain_king");
        if (canon.Contains("chaconne", StringComparison.Ordinal)) sig.Sections.Add("chaconne");
        if (canon.Contains("clair de lune", StringComparison.Ordinal)) sig.Sections.Add("clair_de_lune");
        if (canon.Contains("campanella", StringComparison.Ordinal)) sig.Sections.Add("campanella");
        if (canon.Contains("gute nacht", StringComparison.Ordinal)) sig.Sections.Add("gute_nacht");
        if (canon.Contains("nessun dorma", StringComparison.Ordinal)) sig.Sections.Add("nessun_dorma");
        if (canon.Contains("lucevan", StringComparison.Ordinal)) sig.Sections.Add("lucevan");
        if (canon.Contains("dolci mani", StringComparison.Ordinal)) sig.Sections.Add("dolci_mani");
        if (canon.Contains("vissi d'arte", StringComparison.Ordinal) || canon.Contains("vissi d arte", StringComparison.Ordinal)) sig.Sections.Add("vissi_darte");
        if (canon.Contains("je crois entendre", StringComparison.Ordinal)) sig.Sections.Add("je_crois_entendre");
        if (canon.Contains("sonnenaufgang", StringComparison.Ordinal) || canon.Contains("einleitung", StringComparison.Ordinal)) sig.Sections.Add("sonnenaufgang");
        if (canon.Contains("montagues", StringComparison.Ordinal)) sig.Sections.Add("montagues");
        if (canon.Contains("dance of the knights", StringComparison.Ordinal)) sig.Sections.Add("dance_of_knights");
        if (Regex.IsMatch(canon, @"\b(?:masks|masques)\b")) sig.Sections.Add("masks");
        if (canon.Contains("ondine", StringComparison.Ordinal)) sig.Sections.Add("ondine");
        if (canon.Contains("le gibet", StringComparison.Ordinal)) sig.Sections.Add("le_gibet");
        if (canon.Contains("scarbo", StringComparison.Ordinal)) sig.Sections.Add("scarbo");
        if (canon.Contains("russian dance", StringComparison.Ordinal) || canon.Contains("dance russe", StringComparison.Ordinal) || canon.Contains("trepak", StringComparison.Ordinal)) sig.Sections.Add("trepak");
        if (canon.Contains("arab dance", StringComparison.Ordinal) || canon.Contains("dance arabe", StringComparison.Ordinal) || canon.Contains("arabian dance", StringComparison.Ordinal)) sig.Sections.Add("arab_dance");
        if (canon.Contains("chinese dance", StringComparison.Ordinal) || canon.Contains("dance chinoise", StringComparison.Ordinal)) sig.Sections.Add("chinese_dance");
        if (canon.Contains("sugar plum", StringComparison.Ordinal) || canon.Contains("fee dragee", StringComparison.Ordinal)) sig.Sections.Add("sugar_plum");
        if (canon.Contains("mirlitons", StringComparison.Ordinal) || canon.Contains("reed flutes", StringComparison.Ordinal)) sig.Sections.Add("mirlitons");
        if (canon.Contains("little swans", StringComparison.Ordinal) || canon.Contains("dance des cygnes", StringComparison.Ordinal) || canon.Contains("cygnets", StringComparison.Ordinal)) sig.Sections.Add("little_swans");
        if (canon.Contains("spanish dance", StringComparison.Ordinal) || canon.Contains("dance espagnole", StringComparison.Ordinal)) sig.Sections.Add("spanish_dance");
        if (canon.Contains("neapolitan dance", StringComparison.Ordinal) || canon.Contains("dance napolitaine", StringComparison.Ordinal)) sig.Sections.Add("neapolitan_dance");
        if (!canon.Contains("anitra", StringComparison.Ordinal) && Regex.IsMatch(terminal, @"\bscene\b")) sig.Sections.Add("scene");
        if (canon.Contains("waltz of the flowers", StringComparison.Ordinal)) sig.Sections.Add("waltz_of_flowers");
        else if (Regex.IsMatch(canon, @"\bwaltz\b")) sig.Sections.Add("waltz");
        if (canon.Contains("intermezzo", StringComparison.Ordinal)) sig.Sections.Add("intermezzo");
        if (Regex.IsMatch(canon, @"\bair\b")) sig.Sections.Add("air");
        if (canon.Contains("sarabande", StringComparison.Ordinal)) sig.Sections.Add("sarabande");
        if (canon.Contains("gigue", StringComparison.Ordinal)) sig.Sections.Add("gigue");
        if (canon.Contains("tic-toc-choc", StringComparison.Ordinal)) sig.Sections.Add("tic_toc_choc");
        if (canon.Contains("apres un reve", StringComparison.Ordinal)) sig.Sections.Add("apres_un_reve");
        if (canon.Contains("oriental", StringComparison.Ordinal)) sig.Sections.Add("oriental");
        if (canon.Contains("vocalise", StringComparison.Ordinal)) sig.Sections.Add("vocalise");
        if (canon.Contains("berceuse", StringComparison.Ordinal)) sig.Sections.Add("berceuse");
        if (canon.Contains("pavane", StringComparison.Ordinal)) sig.Sections.Add("pavane");
        if (canon.Contains("jeux d'eau", StringComparison.Ordinal) || canon.Contains("jeux deau", StringComparison.Ordinal)) sig.Sections.Add("jeux_deau");
        if (canon.Contains("carillon", StringComparison.Ordinal)) sig.Sections.Add("carillon");
        if (canon.Contains("farandole", StringComparison.Ordinal)) sig.Sections.Add("farandole");
        if (canon.Contains("jesu joy", StringComparison.Ordinal)) sig.Sections.Add("jesu_joy");
        if (canon.Contains("sonatine", StringComparison.Ordinal) && canon.Contains("minuet", StringComparison.Ordinal)) sig.Sections.Add("sonatine_menuet");
        if (canon.Contains("sinbad", StringComparison.Ordinal)) sig.Sections.Add("sinbad");
        if (canon.Contains("adagietto", StringComparison.Ordinal)) sig.Sections.Add("adagietto");
        if (canon.Contains("meditation", StringComparison.Ordinal)) sig.Sections.Add("meditation");
        if (canon.Contains("black mass", StringComparison.Ordinal)) sig.Sections.Add("black_mass");

        if (sig.IconicWorkKeys.Contains("four_seasons") || sig.StrongCatalogues.Any(k => k is "rv:269" or "rv:315" or "rv:293" or "rv:297"))
        {
            if (canon.Contains("spring", StringComparison.Ordinal) || sig.StrongCatalogues.Contains("rv:269")) sig.Seasons.Add("season_spring");
            if (canon.Contains("summer", StringComparison.Ordinal) || sig.StrongCatalogues.Contains("rv:315")) sig.Seasons.Add("season_summer");
            if (canon.Contains("autumn", StringComparison.Ordinal) || sig.StrongCatalogues.Contains("rv:293")) sig.Seasons.Add("season_autumn");
            if (canon.Contains("winter", StringComparison.Ordinal) || sig.StrongCatalogues.Contains("rv:297")) sig.Seasons.Add("season_winter");
        }
    }

    private static void ExtractClassicalTonalKeys(string canon, HashSet<string> keys)
    {
        if (string.IsNullOrWhiteSpace(canon)) return;

        foreach (Match m in EnglishTonalKeyRegex().Matches(canon))
        {
            string note = m.Groups[1].Value;
            string acc = m.Groups[2].Success ? "_" + m.Groups[2].Value : "";
            string mode = m.Groups[3].Value;
            keys.Add($"{note}{acc}_{mode}");
        }

        foreach (Match m in GermanTonalKeyRegex().Matches(canon))
        {
            string? note = m.Groups[1].Value switch
            {
                "c" => "c", "d" => "d", "e" => "e", "f" => "f", "g" => "g", "a" => "a",
                "h" => "b",
                "b" => "b_flat",
                "cis" => "c_sharp",
                "des" => "d_flat",
                "dis" => "d_sharp",
                "es" => "e_flat",
                "fis" => "f_sharp",
                "ges" => "g_flat",
                "gis" => "g_sharp",
                "as" => "a_flat",
                "ais" => "a_sharp",
                "hes" => "b_flat",
                _ => null,
            };
            if (note is not null)
            {
                string mode = m.Groups[2].Value == "dur" ? "major" : "minor";
                keys.Add($"{note}_{mode}");
            }
        }

        foreach (Match m in FrenchTonalKeyRegex().Matches(canon))
        {
            string? note = m.Groups[1].Value switch
            {
                "ut" or "do" => "c",
                "re" => "d",
                "mi" => "e",
                "fa" => "f",
                "sol" => "g",
                "la" => "a",
                "si" => "b",
                _ => null,
            };
            if (note is not null)
            {
                string acc = m.Groups[2].Value switch
                {
                    "bemol" => "_flat",
                    "diese" => "_sharp",
                    _ => "",
                };
                string mode = m.Groups[3].Value == "majeur" ? "major" : "minor";
                keys.Add($"{note}{acc}_{mode}");
            }
        }
    }

    private static void ExtractClassicalTempos(string canonTitle, string canonMov, string canon, HashSet<string> tempos)
    {
        string source = !string.IsNullOrEmpty(canonMov) ? canonMov : canonTitle;
        if (string.IsNullOrEmpty(source)) source = canon;

        if (Regex.IsMatch(source, @"\ballegro\b")) tempos.Add("allegro");
        if (Regex.IsMatch(source, @"\badagio\b")) tempos.Add("adagio");
        if (Regex.IsMatch(source, @"\bandante\b")) tempos.Add("andante");
        if (Regex.IsMatch(source, @"\bpresto\b")) tempos.Add("presto");
        if (Regex.IsMatch(source, @"\blargo\b")) tempos.Add("largo");
        if (Regex.IsMatch(source, @"\blento\b")) tempos.Add("lento");
        if (Regex.IsMatch(source, @"\bmoderato\b")) tempos.Add("moderato");
        if (Regex.IsMatch(source, @"\bscherzo\b")) tempos.Add("scherzo");
        if (Regex.IsMatch(source, @"\bminuet\b")) tempos.Add("minuet");
        if (Regex.IsMatch(source, @"\brondo\b")) tempos.Add("rondo");
        if (Regex.IsMatch(source, @"\ballegretto\b")) tempos.Add("allegretto");
        if (Regex.IsMatch(source, @"\bvivace\b")) tempos.Add("vivace");
        if (Regex.IsMatch(source, @"\bgrave\b")) tempos.Add("grave");
        if (Regex.IsMatch(source, @"\bmaestoso\b")) tempos.Add("maestoso");
    }

    private static int? ExtractClassicalWorkOrdinal(string canon)
    {
        var m = WorkTypeOrdinalRegex().Match(canon);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n > 0)
        {
            return n;
        }
        return null;
    }

    private static int? ExtractClassicalMovementOrdinal(string canonTitle, string canonMov, string canon)
    {
        string probe = !string.IsNullOrEmpty(canonMov) ? canonMov : canonTitle;
        if (string.IsNullOrEmpty(probe)) probe = canon;

        // Remove work-level ordinals and catalogue numbers before reading movement ordinal
        probe = WorkTypeOrdinalRegex().Replace(probe, " ");
        probe = OpCatalogueRegex().Replace(probe, " ");
        probe = AnyCatalogueStripRegex().Replace(probe, " ");
        probe = BookActPartStripRegex().Replace(probe, " ");

        // Explicit "2nd Movement" / "Variation IX"
        var mOrd = ExplicitMovementOrdinalRegex().Match(probe);
        if (mOrd.Success)
        {
            string tok = mOrd.Groups[1].Success ? mOrd.Groups[1].Value : mOrd.Groups[2].Value;
            if (TryParseRomanOrArabicOrdinal(tok, out int parsed)) return parsed;
        }

        // Roman or Arabic after colon/dash or at start (e.g. ": IV. Jupiter", "- 3. Poco allegretto", "II. Adagio")
        var matches = MovementMarkerOrdinalRegex().Matches(probe);
        if (matches.Count > 0)
        {
            // Prefer the last movement marker in the string (after work title/colon)
            for (int i = matches.Count - 1; i >= 0; i--)
            {
                if (TryParseRomanOrArabicOrdinal(matches[i].Groups[1].Value, out int parsed))
                {
                    return parsed;
                }
            }
        }

        // "No. 4" / "Nr. 12" remaining after Op. X was stripped (e.g. "Op. 142, D. 935: No. 4", "24 Caprices ...: No. 24")
        var noMatches = RemainingNoOrdinalRegex().Matches(probe);
        if (noMatches.Count > 0)
        {
            if (TryParseRomanOrArabicOrdinal(noMatches[^1].Groups[1].Value, out int parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool TryParseRomanOrArabicOrdinal(string token, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(token)) return false;
        string t = token.Trim().ToLowerInvariant();
        if (int.TryParse(t, out int n) && n is >= 1 and <= 48)
        {
            value = n;
            return true;
        }

        value = t switch
        {
            "i" => 1, "ii" => 2, "iii" => 3, "iv" => 4, "v" => 5, "vi" => 6,
            "vii" => 7, "viii" => 8, "ix" => 9, "x" => 10, "xi" => 11, "xii" => 12,
            "xiii" => 13, "xiv" => 14, "xv" => 15, "xvi" => 16, "xvii" => 17, "xviii" => 18,
            _ => 0,
        };
        return value > 0;
    }

    private static void InferImpliedComposers(ClassicalSignature sig, bool hasKkCatalogue)
    {
        if (sig.Composers.Count > 0) return;

        foreach (string cat in sig.StrongCatalogues)
        {
            if (cat.StartsWith("bwv:", StringComparison.Ordinal)) sig.Composers.Add("bach_js");
            else if (cat.StartsWith("hob:", StringComparison.Ordinal)) sig.Composers.Add("haydn");
            else if (cat.StartsWith("hwv:", StringComparison.Ordinal)) sig.Composers.Add("handel");
            else if (cat.StartsWith("wwv:", StringComparison.Ordinal)) sig.Composers.Add("wagner");
            else if (cat.StartsWith("jb1:", StringComparison.Ordinal)) sig.Composers.Add("smetana");
            else if (cat.StartsWith("rv:", StringComparison.Ordinal)) sig.Composers.Add("vivaldi");
        }

        if (hasKkCatalogue) sig.Composers.Add("scarlatti");
        if (sig.IconicWorkKeys.Contains("blue_danube") || sig.IconicWorkKeys.Contains("radetzky_march") || sig.IconicWorkKeys.Contains("pizzicato_polka") || sig.IconicWorkKeys.Contains("neue_pizzicato_polka")) sig.Composers.Add("strauss_j");
        if (sig.IconicWorkKeys.Contains("william_tell")) sig.Composers.Add("rossini");
        if (sig.IconicWorkKeys.Contains("zadok_the_priest") || sig.IconicWorkKeys.Contains("messiah")) sig.Composers.Add("handel");
        if (sig.IconicWorkKeys.Contains("cavalleria_rusticana")) sig.Composers.Add("mascagni");
        if (sig.IconicWorkKeys.Contains("liebesfreud")) sig.Composers.Add("kreisler");
        if (sig.IconicWorkKeys.Contains("concierto_de_aranjuez")) sig.Composers.Add("rodrigo");
        if (sig.IconicWorkKeys.Contains("lark_ascending")) sig.Composers.Add("vaughan_williams");
        if (sig.IconicWorkKeys.Contains("gymnopedie")) sig.Composers.Add("satie");
        if (sig.IconicWorkKeys.Contains("carnival_of_animals")) sig.Composers.Add("saint_saens");
        if (sig.IconicWorkKeys.Contains("symphony_of_psalms")) sig.Composers.Add("stravinsky");
        if (sig.IconicWorkKeys.Contains("turandot") || sig.IconicWorkKeys.Contains("tosca")) sig.Composers.Add("puccini");
        if (sig.IconicWorkKeys.Contains("pecheurs_perles")) sig.Composers.Add("bizet");
        if (sig.IconicWorkKeys.Contains("thais_meditation")) sig.Composers.Add("massenet");
        if (sig.IconicWorkKeys.Contains("peer_gynt")) sig.Composers.Add("grieg");
        if (sig.IconicWorkKeys.Contains("enigma_nimrod")) sig.Composers.Add("elgar");
        if (sig.IconicWorkKeys.Contains("ma_vlast")) sig.Composers.Add("smetana");
        if (sig.IconicWorkKeys.Contains("carmen_fantasy")) sig.Composers.Add("sarasate");
        if (sig.IconicWorkKeys.Contains("tic_toc_choc")) sig.Composers.Add("couperin");
        if (sig.IconicWorkKeys.Contains("jeux_deau") || sig.IconicWorkKeys.Contains("pavane_infante") || sig.IconicWorkKeys.Contains("bolero")) sig.Composers.Add("ravel");
        if (sig.IconicWorkKeys.Contains("scheherazade")) sig.Composers.Add("rimsky_korsakov");
        if (sig.IconicWorkKeys.Contains("zarathustra")) sig.Composers.Add("strauss_r");
        if (sig.IconicWorkKeys.Contains("the_planets")) sig.Composers.Add("holst");
        if (sig.IconicWorkKeys.Contains("four_seasons")) sig.Composers.Add("vivaldi");
        if (sig.IconicWorkKeys.Contains("clair_de_lune")) sig.Composers.Add("debussy");
        if (sig.IconicWorkKeys.Contains("la_campanella")) sig.Composers.Add("liszt");
        if (sig.IconicWorkKeys.Contains("winterreise")) sig.Composers.Add("schubert");
        if (sig.IconicWorkKeys.Contains("imperial_march")) sig.Composers.Add("john_williams");
        if (sig.IconicWorkKeys.Contains("le_onde")) sig.Composers.Add("einaudi");
        if (sig.IconicWorkKeys.Contains("adagio_for_strings")) sig.Composers.Add("barber");
        if (sig.IconicWorkKeys.Contains("apres_un_reve")) sig.Composers.Add("faure");
        if (sig.IconicWorkKeys.Contains("swan_lake") || sig.IconicWorkKeys.Contains("nutcracker")) sig.Composers.Add("tchaikovsky");
        if (sig.IconicWorkKeys.Contains("paganini_caprice_24")) sig.Composers.Add("paganini");
        if (sig.IconicWorkKeys.Contains("mahler_sym_5_adagietto")) sig.Composers.Add("mahler");
    }

    private static void ExtractDistinctiveClassicalWords(string canon, HashSet<string> target)
    {
        string norm = NormalizePreNormalizedTokenText(canon);
        foreach (string w in norm.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (w.Length >= 4 && !ClassicalTitleStopWords.Contains(w) && !IsAsciiDigits(w))
            {
                target.Add(w);
            }
        }
    }

    private static bool AreComposersCompatible(HashSet<string> seedComposers, HashSet<string> candComposers)
    {
        if (seedComposers.Count == 0 || candComposers.Count == 0) return true;
        foreach (string sc in seedComposers)
        {
            if (candComposers.Contains(sc)) return true;
            if (sc == "bach" && candComposers.Contains("bach_js")) return true;
            if (sc == "bach_js" && candComposers.Contains("bach")) return true;
            if (sc == "strauss" && (candComposers.Contains("strauss_j") || candComposers.Contains("strauss_r"))) return true;
            if ((sc == "strauss_j" || sc == "strauss_r") && candComposers.Contains("strauss")) return true;
        }
        return false;
    }

    private static bool AreClassicalFormsCompatible(HashSet<string> seedForms, HashSet<string> candForms)
    {
        if (seedForms.Count == 0 || candForms.Count == 0) return true;
        foreach (string sf in seedForms)
        {
            if (candForms.Contains(sf)) return true;
            if (sf == "concerto" && candForms.Any(cf => cf.EndsWith("concerto", StringComparison.Ordinal))) return true;
            if (sf.EndsWith("concerto", StringComparison.Ordinal) && candForms.Contains("concerto")) return true;
            if (sf == "sonata" && candForms.Any(cf => cf.EndsWith("sonata", StringComparison.Ordinal))) return true;
            if (sf.EndsWith("sonata", StringComparison.Ordinal) && candForms.Contains("sonata")) return true;
        }
        return false;
    }

    private static bool HasConflictingCatalogueSeries(ClassicalSignature seedSig, ClassicalSignature candSig)
    {
        static bool SeriesConflicts(HashSet<string> a, HashSet<string> b, string prefix)
        {
            List<string>? aVals = null;
            List<string>? bVals = null;
            foreach (string x in a) if (x.StartsWith(prefix, StringComparison.Ordinal)) (aVals ??= []).Add(x);
            if (aVals is null) return false;
            foreach (string y in b) if (y.StartsWith(prefix, StringComparison.Ordinal)) (bVals ??= []).Add(y);
            if (bVals is null) return false;
            return !aVals.Any(bVals.Contains);
        }

        string[] prefixes = ["bwv:", "hwv:", "wwv:", "twv:", "woo:", "jb1:", "hob:", "rv:", "k:", "d:", "s:", "l:", "m:", "z:", "g:", "h:"];
        foreach (string pfx in prefixes)
        {
            if (SeriesConflicts(seedSig.StrongCatalogues, candSig.StrongCatalogues, pfx))
            {
                return true;
            }
        }

        if (SeriesConflicts(seedSig.OpusNumbers, candSig.OpusNumbers, "op:"))
        {
            return true;
        }

        foreach (var (opKey, seedSub) in seedSig.OpSubNumbers)
        {
            if (candSig.OpSubNumbers.TryGetValue(opKey, out int candSub) && seedSub != candSub)
            {
                return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> UniqueNamedSections = new(StringComparer.Ordinal)
    {
        "lacrimosa", "introitus", "dies_irae", "pie_jesu", "hallelujah",
        "nimrod", "jupiter", "mars", "aquarium", "the_swan", "vltava",
        "morning", "mountain_king", "chaconne", "clair_de_lune", "campanella",
        "gute_nacht", "nessun_dorma", "lucevan", "je_crois_entendre",
        "sonnenaufgang", "montagues", "dance_of_knights", "waltz_of_flowers",
        "air", "tic_toc_choc", "apres_un_reve", "oriental", "vocalise",
        "jesu_joy", "sinbad", "adagietto", "meditation", "alla_turca", "black_mass"
    };

    private static readonly HashSet<string> NamedDisjointSections = new(StringComparer.Ordinal)
    {
        "allemande", "courante", "sarabande", "minuet", "bourree", "gavotte",
        "loure", "gigue", "chaconne", "prelude", "fugue", "aria", "aria_da_capo",
        "variatio", "tema", "trio_sonata", "ricercar", "canon_piece", "ondine",
        "le_gibet", "scarbo", "anitra", "morning", "masks", "dance_of_knights",
        "trepak", "arab_dance", "chinese_dance", "sugar_plum", "mirlitons",
        "little_swans", "spanish_dance", "neapolitan_dance", "lucevan",
        "dolci_mani", "vissi_darte", "badinerie", "passepied", "polonaise", "alla_turca"
    };

    internal static LocalLibraryTrackRef? ResolveClassicalWorkFallback(
        ImportedTrackSeed seed,
        ClassicalSignature seedSig,
        VersionQualifiers seedHardQualifiers,
        VersionQualifiers seedSoftQualifiers,
        bool seedIsLive,
        HashSet<string> seedArtistTokens,
        string seedArtistFlat,
        IReadOnlyList<string> truncatedPrefixes,
        string seedAlbumNorm,
        int seedDurationMs,
        IReadOnlyDictionary<string, List<IndexedTrack>> byClassicalKey)
    {
        if (seedSig.IsRecomposedOrAfter || seedSig.IndexKeys.Count == 0) return null;

        const int maxPool = 500;
        var seenUids = new HashSet<string>(StringComparer.Ordinal);
        var pool = new List<IndexedTrack>();

        foreach (string key in seedSig.IndexKeys)
        {
            if (!byClassicalKey.TryGetValue(key, out var list)) continue;
            foreach (var cand in list)
            {
                if (pool.Count >= maxPool) break;
                if (seenUids.Add(cand.Track.TrackUid))
                {
                    pool.Add(cand);
                }
            }
            if (pool.Count >= maxPool) break;
        }

        if (pool.Count == 0) return null;

        IndexedTrack? bestCand = null;
        CandidateRank bestRank = default;

        foreach (var cand in pool)
        {
            if (cand.HardQualifiers != seedHardQualifiers) continue;
            if (!AreSoftQualifiersCompatible(seedSoftQualifiers, cand, out bool isSoftFallback) || isSoftFallback) continue;

            var candSig = cand.ClassicalSig;
            if (candSig is null) continue;

            if (!AreComposersCompatible(seedSig.Composers, candSig.Composers)) continue;
            if (HasConflictingCatalogueSeries(seedSig, candSig)) continue;
            if (!AreClassicalFormsCompatible(seedSig.Forms, candSig.Forms)) continue;

            if (seedSig.WorkOrdinal.HasValue && candSig.WorkOrdinal.HasValue
                && seedSig.WorkOrdinal.Value != candSig.WorkOrdinal.Value)
            {
                continue;
            }

            if (seedSig.Acts.Count > 0 && candSig.Acts.Count > 0 && !seedSig.Acts.Any(candSig.Acts.Contains))
            {
                continue;
            }

            if (seedSig.Seasons.Count > 0 && candSig.Seasons.Count > 0 && !seedSig.Seasons.Any(candSig.Seasons.Contains))
            {
                continue;
            }

            // Work identity check: must share either a strong catalogue, an iconic work key,
            // or opus + (form or distinctive title word).
            bool sharedStrongCat = seedSig.StrongCatalogues.Any(candSig.StrongCatalogues.Contains);
            bool sharedIconic = seedSig.IconicWorkKeys.Any(candSig.IconicWorkKeys.Contains);
            bool sharedOpus = seedSig.OpusNumbers.Any(candSig.OpusNumbers.Contains);

            if ((seedSig.IconicWorkKeys.Contains("wtc") || candSig.IconicWorkKeys.Contains("wtc")) && !sharedStrongCat)
            {
                continue;
            }

            if (!sharedStrongCat && !sharedIconic)
            {
                if (!sharedOpus) continue;
                bool formMatched = seedSig.Forms.Count > 0 && seedSig.Forms.Any(candSig.Forms.Contains);
                bool wordMatched = seedSig.DistinctiveWords.Any(candSig.DistinctiveWords.Contains);
                if (!formMatched && !wordMatched) continue;
            }

            if (!sharedIconic && seedSig.TonalKeys.Count > 0 && candSig.TonalKeys.Count > 0
                && !seedSig.TonalKeys.Any(candSig.TonalKeys.Contains))
            {
                continue;
            }

            bool sharedOpSub = false;
            foreach (var (opKey, sSub) in seedSig.OpSubNumbers)
            {
                if (candSig.OpSubNumbers.TryGetValue(opKey, out int cSub))
                {
                    if (sSub != cSub) { sharedOpSub = false; goto NextCandidate; }
                    sharedOpSub = true;
                }
            }

            // Guard against K. 87 / S. / M. / D. / Op. collisions when composer was missing on seed
            if (!sharedIconic && seedSig.Composers.Count == 0)
            {
                bool formOrWordOk = (seedSig.Forms.Count > 0 && seedSig.Forms.Any(candSig.Forms.Contains))
                    || seedSig.DistinctiveWords.Any(candSig.DistinctiveWords.Contains);
                if (!formOrWordOk) continue;

                if (!sharedStrongCat)
                {
                    bool hasDisambiguator = (seedSig.TonalKeys.Count > 0 && seedSig.TonalKeys.Any(candSig.TonalKeys.Contains))
                        || (seedSig.WorkOrdinal.HasValue && candSig.WorkOrdinal == seedSig.WorkOrdinal && seedSig.WorkOrdinal >= 2)
                        || seedSig.DistinctiveWords.Any(candSig.DistinctiveWords.Contains)
                        || seedSig.Sections.Any(candSig.Sections.Contains)
                        || sharedOpSub;
                    if (!hasDisambiguator) continue;
                }
            }

            // Guard distinctive section keywords (e.g. Aria vs Variatio, Prelude vs Fugue, Overture vs Act I, Lacrimosa vs Dies Irae)
            bool isSingleMovementIconic = seedSig.IconicWorkKeys.Any(k =>
                candSig.IconicWorkKeys.Contains(k) && k is "blue_danube" or "william_tell" or "zadok_the_priest" or "liebesfreud"
                    or "pizzicato_polka" or "neue_pizzicato_polka" or "radetzky_march" or "lark_ascending" or "cavalleria_rusticana"
                    or "pavane_infante" or "jeux_deau" or "bolero" or "adagio_for_strings"
                    or "imperial_march" or "merry_go_round" or "le_onde" or "clair_de_lune"
                    or "la_campanella" or "tic_toc_choc" or "apres_un_reve" or "brahms_wiegenlied"
                    or "rach_vocalise" or "bach_gounod_ave_maria" or "thais_meditation"
                    or "enigma_nimrod" or "paganini_caprice_24" or "mahler_sym_5_adagietto");

            bool sharedSection = false;
            if (seedSig.Sections.Count > 0)
            {
                if (seedSig.Sections.Contains("overture")
                    && !candSig.Sections.Contains("overture")
                    && candSig.Acts.Count > 0)
                {
                    continue;
                }

                sharedSection = seedSig.Sections.Any(candSig.Sections.Contains);
                if (!sharedSection)
                {
                    if (candSig.Sections.Count > 0) continue;
                    if (!isSingleMovementIconic) continue;
                }

                // If candidate carries a disjoint named dance/aria/movement-type, require overlap within that set
                if (candSig.Sections.Any(NamedDisjointSections.Contains)
                    && seedSig.Sections.Any(NamedDisjointSections.Contains)
                    && !seedSig.Sections.Any(s => NamedDisjointSections.Contains(s) && candSig.Sections.Contains(s)))
                {
                    continue;
                }
            }
            else if (candSig.Sections.Count > 0 && !isSingleMovementIconic)
            {
                continue;
            }

            // Guard movement / piece ordinals strictly (unless WTC or UniqueNamedSection already locks the exact piece)
            bool isWtcSectionMatch = sharedStrongCat && seedSig.IconicWorkKeys.Contains("wtc") && sharedSection;
            bool hasUniqueSectionMatch = seedSig.Sections.Any(s => UniqueNamedSections.Contains(s) && candSig.Sections.Contains(s));

            if (!isWtcSectionMatch && !hasUniqueSectionMatch)
            {
                if (seedSig.MovementOrdinal.HasValue)
                {
                    int seedMov = seedSig.MovementOrdinal.Value;
                    if (candSig.MovementOrdinal.HasValue)
                    {
                        if (candSig.MovementOrdinal.Value != seedMov) continue;
                    }
                    else
                    {
                        bool matchedSub = candSig.OpSubNumbers.Values.Contains(seedMov);
                        if (!matchedSub && !sharedSection) continue;
                    }
                }
                else if (candSig.MovementOrdinal.HasValue)
                {
                    int candMov = candSig.MovementOrdinal.Value;
                    if (seedSig.OpSubNumbers.Count > 0)
                    {
                        if (!seedSig.OpSubNumbers.Values.Contains(candMov)) continue;
                    }
                    else if (!isSingleMovementIconic && !sharedSection)
                    {
                        continue;
                    }
                }

                if (!isSingleMovementIconic && sharedIconic && !sharedSection
                    && !(seedSig.MovementOrdinal.HasValue && candSig.MovementOrdinal == seedSig.MovementOrdinal))
                {
                    continue;
                }
            }

            // Guard tempo compatibility for standard multi-movement works without a shared named section
            if (!sharedSection && seedSig.Tempos.Count > 0 && candSig.Tempos.Count > 0
                && !seedSig.Tempos.Any(candSig.Tempos.Contains))
            {
                continue;
            }

            // Rank candidates: prioritize performer overlap + exact section/ordinal/duration/lossless quality
            int artistScore = ScoreArtistMatch(seedArtistTokens, seedArtistFlat, cand, truncatedPrefixes);
            int confidenceScore = 700
                + (sharedStrongCat ? 60 : 0)
                + (sharedIconic ? 40 : 0)
                + (sharedSection ? 50 : 0)
                + (seedSig.MovementOrdinal.HasValue && candSig.MovementOrdinal == seedSig.MovementOrdinal ? 30 : 0);

            var rank = ComputeCandidateRank(
                titleScore: confidenceScore,
                artistScore: artistScore,
                seedIsLive: seedIsLive,
                seedAlbumNorm: seedAlbumNorm,
                seedDurationMs: seedDurationMs,
                cand: cand);

            if (bestCand is null || rank.CompareTo(bestRank) > 0)
            {
                bestCand = cand;
                bestRank = rank;
            }

            NextCandidate: ;
        }

        return bestCand?.Track;
    }

    [GeneratedRegex(@"\b(?:recomposed|inspired\s+by)\b|[\(\[【]\s*after\s+[^\)\]】]*[\)\]】]|\bafter\s+adagio\s+from\b")]
    private static partial Regex RecomposedOrInspiredRegex();

    [GeneratedRegex(@"[\(\[【]\s*(?:inspired\s+by|after)\b[^\)\]】]*[\)\]】]")]
    private static partial Regex AfterOrInspiredParenRegex();

    [GeneratedRegex(@"\bop\.?\s*posth\.?\s*")]
    private static partial Regex OpPosthRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])kv\.?\s*")]
    private static partial Regex KvCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])kk\.?\s*")]
    private static partial Regex KkCatalogueRegex();

    [GeneratedRegex(@"\bjb\s*1\s*[:\s]\s*")]
    private static partial Regex Jb1CatalogueRegex();

    [GeneratedRegex(@"\b(?:symphonie|sinfonie|klaviersonate|sonate|violinkonzert|klavierkonzert|klarinettenkonzert|cellosonate|ouverture|praeludium|preludio|menuetto|menuet|menuett|minueto|corrente|valse|danse)\b")]
    private static partial Regex ClassicalWordCanonRegex();

    [GeneratedRegex(@"\bbwv\.?\s*(\d+[a-z]?)\b(?!\s*[-–—]\s*\d)")]
    private static partial Regex BwvMatchRegex();

    [GeneratedRegex(@"\bhwv\.?\s*(\d+[a-z]?)\b")]
    private static partial Regex HwvMatchRegex();

    [GeneratedRegex(@"\bwwv\.?\s*(\d+[a-z]?)\b")]
    private static partial Regex WwvMatchRegex();

    [GeneratedRegex(@"\btwv\.?\s*(\d+[a-z]?)\b")]
    private static partial Regex TwvMatchRegex();

    [GeneratedRegex(@"\bwoo\.?\s*(\d+[a-z]?)\b")]
    private static partial Regex WooMatchRegex();

    [GeneratedRegex(@"\bjb1\.?\s*(\d+)\b")]
    private static partial Regex Jb1MatchRegex();

    [GeneratedRegex(@"\bhob\.?\s*(i{1,3}|iv|vi{0,3}b?|xvi{0,2}|1)\s*[:./-]?\s*(\d+)\b")]
    private static partial Regex HobMatchRegex();

    [GeneratedRegex(@"\brv\.?\s*(\d+[a-z]?)\b")]
    private static partial Regex RvMatchRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])r\.?\s*(\d{2,4}[a-z]?)\b")]
    private static partial Regex ShortRCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])k\.?\s*(\d{1,4}[a-z]?)\b")]
    private static partial Regex KCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])d\.?\s*(\d{2,4}[a-z]?)\b")]
    private static partial Regex DCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])s\.?\s*(\d{2,4}[a-z]?)\b")]
    private static partial Regex SCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])l\.?\s*(\d{2,3}[a-z]?)\b")]
    private static partial Regex LCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])m\.?\s*(\d{1,3}[a-z]?)\b")]
    private static partial Regex MCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])z\.?\s*(\d{2,3}[a-z]?)\b")]
    private static partial Regex ZCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])g\.?\s*(\d{2,3}[a-z]?)\b")]
    private static partial Regex GCatalogueRegex();

    [GeneratedRegex(@"(?:^|[\s,(;])h\.?\s*(\d{2,3}[a-z]?)\b")]
    private static partial Regex HCatalogueRegex();

    [GeneratedRegex(@"\bop\.?\s*(\d{1,3}(?:[a-z]|bis|ter)?)(?:\s*(?:,|:|\s|-|/)\s*(?:no|nr)\.?\s*(\d{1,2})\b|\s*/\s*(\d{1,2})\b|\s+([1-9]\d?)\b(?!\s*\.\s*[a-z]))?")]
    private static partial Regex OpCatalogueRegex();

    [GeneratedRegex(@"\b(?:(?:symphony|violin concerto|piano concerto|clarinet concerto|cello concerto|oboe concerto|brandenburg concerto|concerto grosso|piano sonata|keyboard sonata|violin sonata|cello sonata|string quartet|string quintet|piano quartet|piano trio|partita|(?:orchestral |english |french |cello )?suite|serenade|divertimento)\s*(?:no\.?|nr\.?)?|(?:nocturne|etude|mazurka|waltz|impromptu|moment musical|ballade|polonaise|rhapsody|caprice)\s+(?:no\.?|nr\.?))\s*(\d{1,3})\b")]
    private static partial Regex WorkTypeOrdinalRegex();

    [GeneratedRegex(@"\b(?:op|bwv|hwv|wwv|twv|woo|jb1|rv|ms|kk|kv|k|d|s|l|m|z|g|h|r)(?:\.\s*|\s+)(?=\d)[a-z0-9/-]+|\bhob\.?\s*(?:[ivx]+|\d+)[:./-]\d+\b")]
    private static partial Regex AnyCatalogueStripRegex();

    [GeneratedRegex(@"\b(?:act|atto|pt|part|book|livre)\s*(?:[ivx]+|\d+)\b|\b\d+e\s+ordre\b")]
    private static partial Regex BookActPartStripRegex();

    [GeneratedRegex(@"\b(?:(\d{1,2})(?:st|nd|rd|th)\s+movement|variatio(?:n)?\s+([ivx]+|\d{1,2}))\b")]
    private static partial Regex ExplicitMovementOrdinalRegex();

    [GeneratedRegex(@"(?:^|[:\-–—]\s*|\s+)([ivx]+|\d{1,2})(?:\.|\s+-)\s*(?=[a-z(""])")]
    private static partial Regex MovementMarkerOrdinalRegex();

    [GeneratedRegex(@"\b(?:no|nr)\.?\s*(\d{1,2})\b")]
    private static partial Regex RemainingNoOrdinalRegex();

    [GeneratedRegex(@"\bin\s+([a-g])(?:[- ]?(flat|sharp))?\s+(major|minor)\b")]
    private static partial Regex EnglishTonalKeyRegex();

    [GeneratedRegex(@"\b(c|d|e|f|g|a|h|b|cis|des|dis|es|fis|ges|gis|as|ais|hes)\s*-\s*(dur|moll)\b")]
    private static partial Regex GermanTonalKeyRegex();

    [GeneratedRegex(@"\ben\s+(ut|do|re|mi|fa|sol|la|si)(?:\s+(bemol|diese))?\s+(majeur|mineur)\b")]
    private static partial Regex FrenchTonalKeyRegex();
}
