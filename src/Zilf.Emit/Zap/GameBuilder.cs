/* Copyright 2010-2026 Tara McGrew
 * 
 * This file is part of ZILF.
 * 
 * ZILF is free software: you can redistribute it and/or modify it
 * under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 * 
 * ZILF is distributed in the hope that it will be useful, but
 * WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
 * General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with ZILF.  If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Zilf.Common.StringEncoding;
using Zilf.Emit.Intermediate;

namespace Zilf.Emit.Zap
{
    [Flags]
    public enum GameBuilderOptions
    {
        None = 0,
        WantDebugInfo = 1,
        WantFrequentWords = 2,

        /// <summary>
        /// Disables routine IR optimization while retaining normal IR construction and lowering.
        /// Intended for diagnostics and optimizer differential tests.
        /// </summary>
        DisableIrOptimization = 4,

        /// <summary>
        /// Emits directly to the target routine builder without constructing routine IR.
        /// </summary>
        DisableRoutineIr = 8,
    }

    public sealed partial class GameBuilder : IGameBuilder, IInliningCostModel
    {
        const string INDENT = "\t";

        internal static readonly NumericOperand ZERO = new(0);

        internal static readonly NumericOperand ONE = new(1);

        static readonly ConstantLiteralOperand VOCAB = new("VOCAB");

        // all global names go in here
        readonly Dictionary<string, string> symbols = new(250);

        readonly List<ObjectBuilder> objects = new(100);
        readonly Dictionary<string, PropertyBuilder> props = new(32);
        readonly Dictionary<string, FlagBuilder> flags = new(32);
        readonly Dictionary<string, IOperand> constants = new(100);
        readonly List<GlobalBuilder> globals = new(100);
        readonly List<TableBuilder> impureTables = new(10);
        readonly List<TableBuilder> pureTables = new(10);
        readonly List<WordBuilder> vocabulary = new(100);
        readonly IrRoutineCoordinator irRoutineCoordinator = new();
        private List<RoutineBuilder>? pendingPeepholes;
        readonly HashSet<char> siBreaks = new();
        readonly Dictionary<string, IOperand> stringPool = new(100);
        readonly Dictionary<int, NumericOperand> numberPool = new(50);
        readonly Dictionary<char, ConstantLiteralOperand> unicodeCharPool = new();

        List<ushort>? unicodeTranslationTableEntries;
        string? unicodeTranslationTableName;
        ConstantLiteralOperand? unicodeTranslationTableOperand;

        readonly IZapStreamFactory streamFactory;
        internal readonly int zversion;
        internal readonly DebugFileBuilder? debug;
        internal readonly AbbrevFinder? abbrevs;
        internal readonly bool optimizeRoutineIr;
        internal readonly bool useRoutineIr;
        readonly GameOptions options;

        InliningCost IInliningCostModel.EstimateOperation(InliningOperationClass operation,
            IReadOnlyList<InliningOperandClass> operands, bool storesResult, bool branches) =>
            ZapInstructionCost.Estimate(operation, operands, storesResult, branches);

#if DEBUG
        readonly Dictionary<string, (int Applications, int InstructionsSaved)> peepholeStats = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> compilerOptimizationStats = new(StringComparer.Ordinal);
#endif

        IRoutineBuilder? entryRoutine;

        Stream? stream;
        TextWriter writer;

        /// <exception cref="ArgumentOutOfRangeException"><paramref name="zversion"/> is not a supported Z-machine version.</exception>
        /// <exception cref="ArgumentException"><paramref name="gameOptions"/> is the wrong type for this Z-machine version.</exception>
        public GameBuilder(int zversion, IZapStreamFactory streamFactory, GameBuilderOptions builderOptions = GameBuilderOptions.None,
             GameOptions? gameOptions = null)
        {
            if (!IsSupportedZversion(zversion))
                throw new ArgumentOutOfRangeException(nameof(zversion), "Unsupported Z-machine version");
            this.zversion = zversion;
            this.streamFactory = streamFactory ?? throw new ArgumentNullException(nameof(streamFactory));
            GetOptionsTypeForZVersion(zversion, out var requiredOptionsType, out var concreteOptionsType);

            if (gameOptions != null)
            {
                const string SOptionsNotCompatible = "Options not compatible with this Z-machine version";

                if (requiredOptionsType.IsInstanceOfType(gameOptions))
                {
                    this.options = gameOptions;
                }
                else
                {
                    throw new ArgumentException(SOptionsNotCompatible, nameof(gameOptions));
                }
            }
            else
            {
                this.options = (GameOptions?)Activator.CreateInstance(concreteOptionsType)
                    ?? throw new InvalidOperationException("Failed to construct options");
            }

            debug = builderOptions.HasFlag(GameBuilderOptions.WantDebugInfo) ? new DebugFileBuilder() : null;
            abbrevs = builderOptions.HasFlag(GameBuilderOptions.WantFrequentWords) ? new AbbrevFinder() : null;
            optimizeRoutineIr = !builderOptions.HasFlag(GameBuilderOptions.DisableIrOptimization);
            useRoutineIr = !builderOptions.HasFlag(GameBuilderOptions.DisableRoutineIr);

            stream = streamFactory.CreateMainStream();
            writer = new StreamWriter(stream);

            Begin();
        }

        public void Dispose()
        {
            writer?.Dispose();
            stream?.Dispose();
        }

        static void GetOptionsTypeForZVersion(int zversion, out Type requiredOptionsType,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
            out Type concreteOptionsType)
        {
            switch (zversion)
            {
                case 3:
                    requiredOptionsType = typeof(GameOptions.V3);
                    concreteOptionsType = typeof(GameOptions.V3);
                    break;

                case 4:
                    requiredOptionsType = typeof(GameOptions.V4Plus);
                    concreteOptionsType = typeof(GameOptions.V4);
                    break;

                case 5:
                case 7:
                case 8:
                    requiredOptionsType = typeof(GameOptions.V5Plus);
                    concreteOptionsType = typeof(GameOptions.V5);
                    break;

                case 6:
                    requiredOptionsType = typeof(GameOptions.V6);
                    concreteOptionsType = typeof(GameOptions.V6);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(zversion));
            }
        }

        static bool IsSupportedZversion(int zversion) => zversion >= 1 && zversion <= 8;

        void Begin()
        {
            if (zversion == 3)
            {
                var v3Options = (GameOptions.V3)options;
                if (v3Options.TimeStatusLine)
                {
                    writer.WriteLine(INDENT + ".TIME");
                }
                if (v3Options.SoundEffects)
                {
                    writer.WriteLine(INDENT + ".SOUND");
                }
            }
            else if (zversion > 3)
            {
                writer.WriteLine(INDENT + ".NEW {0}", zversion);

                if (zversion == 4)
                {
                    var v4Options = (GameOptions.V4)options;
                    if (v4Options.SoundEffects)
                    {
                        writer.WriteLine(INDENT + ".SOUND");
                    }
                }
                else
                {
                    // character set
                    var v5Options = (GameOptions.V5Plus)options;
                    if (v5Options.LanguageEscapeChar != null)
                    {
                        writer.WriteLine(INDENT + ".LANG {0},{1}", v5Options.LanguageId, (ushort)v5Options.LanguageEscapeChar);
                    }
                    if (v5Options.Charset0 != null || v5Options.Charset1 != null || v5Options.Charset2 != null)
                    {
                        writer.WriteLine(INDENT + ".CHRSET 0," + ExpandChrSet(v5Options.Charset0));
                        writer.WriteLine(INDENT + ".CHRSET 1," + ExpandChrSet(v5Options.Charset1));
                        writer.WriteLine(INDENT + ".CHRSET 2," + ExpandChrSet(v5Options.Charset2));
                    }

                    // build the header
                    writer.WriteLine();
                    writer.WriteLine(INDENT + ".BYTE {0}", zversion);
                    writer.WriteLine(INDENT + ".BYTE FLAGS");
                    writer.WriteLine(INDENT + ".WORD RELEASEID");
                    writer.WriteLine(INDENT + ".WORD ENDLOD");
                    writer.WriteLine(INDENT + ".WORD START");
                    writer.WriteLine(INDENT + ".WORD VOCAB");
                    writer.WriteLine(INDENT + ".WORD OBJECT");
                    writer.WriteLine(INDENT + ".WORD GLOBAL");
                    writer.WriteLine(INDENT + ".WORD IMPURE");
                    writer.WriteLine(INDENT + ".WORD FLAGS2");
                    writer.WriteLine(INDENT + ".BYTE 0,0,0,0,0,0");     // serial
                    writer.WriteLine(INDENT + ".WORD WORDS");
                    writer.WriteLine(INDENT + ".WORD 0,0");             // length, checksum

                    writer.WriteLine(INDENT + ".WORD 0");       // $1E interpreter number/version
                    writer.WriteLine(INDENT + ".WORD 0");       // $20 screen height/width (characters)
                    writer.WriteLine(INDENT + ".WORD 0");       // $22 screen width (units)
                    writer.WriteLine(INDENT + ".WORD 0");       // $24 screen height (units)
                    writer.WriteLine(INDENT + ".WORD 0");       // $26 font width/height (units) (height/width in V6)
                    writer.WriteLine(INDENT + ".WORD {0}", UsePackingOffsets ? "FOFF" : "0");     // $28 routines offset (V6-7)
                    writer.WriteLine(INDENT + ".WORD {0}", UsePackingOffsets ? "SOFF" : "0");     // $2A strings offset (V6-7)
                    writer.WriteLine(INDENT + ".WORD 0");       // $2C default background/foreground color
                    writer.WriteLine(INDENT + ".WORD TCHARS");  // $2E terminating characters table
                    writer.WriteLine(INDENT + ".WORD 0");       // $30 output stream 3 width accumulator (V6)
                    writer.WriteLine(INDENT + ".WORD 0");       // $32 Z-Machine Standard revision number
                    writer.WriteLine(INDENT + ".WORD CHRSET");  // $34 alphabet table
                    writer.WriteLine(INDENT + ".WORD EXTAB");   // $36 header extension table
                    writer.WriteLine(INDENT + ".WORD 0");       // $38 unused
                    writer.WriteLine(INDENT + ".WORD 0");       // $3A unused
                    writer.WriteLine(INDENT + ".WORD 0");       // $3C unused (Inform version number part 1)
                    writer.WriteLine(INDENT + ".WORD 0");       // $3E unused (Inform version number part 2)
                }
            }

            writer.WriteLine();
            writer.WriteLine(INDENT + ".INSERT \"{0}\"", streamFactory.GetFrequentWordsFileName(false));
            writer.WriteLine(INDENT + ".INSERT \"{0}\"", streamFactory.GetDataFileName(false));
            writer.WriteLine();
            writer.WriteLine(INDENT + ".CREATOR \"{0}\"", Metadata.GetCreatorString());
        }

        static string ExpandChrSet(string? alphabet)
        {
            var sb = new StringBuilder(100);
            alphabet ??= "";

            for (int i = 26; i > alphabet.Length; i--)
            {
                sb.Append("32,");
            }

            foreach (char c in alphabet)
            {
                sb.Append(UnicodeTranslation.ToZscii(c));
                sb.Append(',');
            }

            sb.Remove(sb.Length - 1, 1);
            return sb.ToString();
        }

        public IDebugFileBuilder? DebugFile => debug;

        public IGameOptions Options => options;

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public IOperand DefineConstant(string name, IOperand value)
        {
            name = SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            constants.Add(name, value);
            symbols.Add(name, "constant");

            return value switch
            {
                INumericOperand num => new NumericConstantOperand(name, num.Value),
                _ => new ConstantLiteralOperand(name),
            };
        }

        internal bool TryGetNumericConstantValue(string name, out int value)
        {
            if (constants.TryGetValue(name, out var operand) && operand is INumericOperand numeric)
            {
                value = numeric.Value;
                return true;
            }

            value = default;
            return false;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public IGlobalBuilder DefineGlobal(string name)
        {
            name = SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            var gb = new GlobalBuilder(name);
            globals.Add(gb);
            symbols.Add(name, "global");
            return gb;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public ITableBuilder DefineTable(string? name, bool pure)
        {
            if (name == null)
                name = "T?" + Convert.ToString(pureTables.Count + impureTables.Count);
            else
                name = SanitizeSymbol(name);

            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            var tb = new TableBuilder(name);
            if (pure)
                pureTables.Add(tb);
            else
                impureTables.Add(tb);
            symbols.Add(name, "table");
            return tb;
        }

        public IOperand DefineUnicodeTranslationTable(IEnumerable<char> characters)
        {
            if (unicodeTranslationTableEntries != null)
                throw new ArgumentException("Unicode translation table already defined", nameof(characters));

            unicodeTranslationTableName = "UNITBL";
            unicodeTranslationTableEntries = characters.Select(c => (ushort)c).ToList();
            unicodeTranslationTableOperand = new ConstantLiteralOperand(unicodeTranslationTableName);

            return unicodeTranslationTableOperand;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined; or <paramref name="entryPoint"/> is <see langword="true"/> and an entry point routine is alrady defined.</exception>
        public IRoutineBuilder DefineRoutine(string name, bool entryPoint, bool cleanStack)
        {
            name = SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            if (entryPoint && entryRoutine != null)
                throw new ArgumentException("Entry routine already defined");

            var target = new RoutineBuilder(this, name, entryPoint, cleanStack);
            IRoutineBuilder result = useRoutineIr
                ? new IrRoutineBuilder(target, IrNumericSemantics.ZMachine16, optimizeRoutineIr, MakeOperand,
                preferConstantHome: operand => operand is not INumericOperand numeric ||
                    (ushort)numeric.Value > byte.MaxValue,
                recordOptimizationStats: irRoutineCoordinator.RecordOptimizationStatistics,
                deferFinalization: irRoutineCoordinator.Add, costPolicy: ZapIrOptimizationCostPolicy.Instance)
                : target;
            symbols.Add(name, "routine");

            if (entryPoint)
                entryRoutine = result;

            return result;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public IObjectBuilder DefineObject(string name)
        {
            name = SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            var result = new ObjectBuilder(name);
            objects.Add(result);
            symbols.Add(name, "object");
            return result;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public IPropertyBuilder DefineProperty(string name)
        {
            name = "P?" + SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            int num = MaxProperties - props.Count;  // property numbers start at 1

            var result = new PropertyBuilder(name, num);
            props.Add(name, result);
            symbols.Add(name, "property");
            return result;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="name"/> is already defined.</exception>
        public IFlagBuilder DefineFlag(string name)
        {
            name = SanitizeSymbol(name);
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(name));

            int max = MaxFlags - 1;     // flag numbers start at 0
            int num = max - flags.Count;

            var result = new FlagBuilder(name, num);
            flags.Add(name, result);
            symbols.Add(name, "flag");
            return result;
        }

        /// <exception cref="ArgumentException">A symbol called <paramref name="word">W?WORD</paramref> is already defined.</exception>
        public IWordBuilder DefineVocabularyWord(string word)
        {
            string name = "W?" + SanitizeSymbol(word.ToUpperInvariant());
            if (symbols.ContainsKey(name))
                throw new ArgumentException("Global symbol already defined: " + name, nameof(word));

            var result = new WordBuilder(name, word.ToLowerInvariant());
            vocabulary.Add(result);
            symbols.Add(name, "word");
            return result;
        }

        public void RemoveVocabularyWord(string word)
        {
            string name = "W?" + SanitizeSymbol(word.ToUpperInvariant());
            if (symbols.Remove(name))
            {
                vocabulary.RemoveAll(wb => wb.Name == name);
            }
        }

        public ICollection<char> SelfInsertingBreaks => siBreaks;

        public static string SanitizeString(string text)
        {
            // escape '"' as '""'
            var sb = new StringBuilder(text);

            for (int i = sb.Length - 1; i >= 0; i--)
                if (sb[i] == '"')
                    sb.Insert(i, '"');

            return sb.ToString();
        }

        public static string SanitizeSymbol(string symbol)
        {
            switch (symbol)
            {
                case ".":
                    return "$PERIOD";
                case ",":
                    return "$COMMA";
                case "\"":
                    return "$QUOTE";
                case "'":
                    return "$APOSTROPHE";
            }

            var sb = new StringBuilder(symbol);

            for (int i = 0; i < sb.Length; i++)
            {
                char c = sb[i];
                if (char.IsLetterOrDigit(c) || c == '?' || c == '#' || c == '-')
                    continue;

                sb[i] = '$';
                sb.Insert(i + 1, ((ushort)c).ToString("x4"));
                i += 4;
            }

            return sb.ToString();
        }

        public INumericOperand MakeOperand(int value)
        {
            switch (value)
            {
                case 0:
                    return ZERO;

                case 1:
                    return ONE;

                default:
                    if (numberPool.TryGetValue(value, out var result) == false)
                    {
                        result = new NumericOperand(value);
                        numberPool.Add(value, result);
                    }
                    return result;
            }
        }

        public IOperand MakeOperand(char value)
        {
            if (value < 127)
                return MakeOperand((int)value);

            if (unicodeCharPool.TryGetValue(value, out var operand))
                return operand;

            var symbol = $"UNICHR${(ushort)value:x4}";
            operand = new ConstantLiteralOperand(symbol);
            unicodeCharPool.Add(value, operand);
            return operand;
        }

        public IOperand MakeOperand(string value)
        {
            if (stringPool.TryGetValue(value, out var result) == false)
            {
                result = new ConstantLiteralOperand("STR?" + stringPool.Count);
                stringPool.Add(value, result);
            }
            return result;
        }

        public int MaxPropertyLength => zversion > 3 ? 64 : 8;
        public int MaxProperties => zversion > 3 ? 63 : 31;
        public int MaxFlags => zversion > 3 ? 48 : 32;
        public int MaxCallArguments => zversion > 3 ? 7 : 3;

        bool UsePackingOffsets => zversion == 6 || zversion == 7;

        public INumericOperand Zero => ZERO;
        public INumericOperand One => ONE;
        public IConstantOperand VocabularyTable => VOCAB;

        public bool IsGloballyDefined(string name, [NotNullWhen(true)] out string? type) => symbols.TryGetValue(name, out type);

        public void RecordCompilerOptimizationStatistic(string name, int count)
        {
#if DEBUG
            compilerOptimizationStats[name] = compilerOptimizationStats.GetValueOrDefault(name) + count;
#endif
        }

        internal bool DeferPeepholeOptimization(RoutineBuilder routine)
        {
            if (pendingPeepholes == null)
                return false;
            pendingPeepholes.Add(routine);
            return true;
        }

        public void Finish()
        {
            irRoutineCoordinator.SetPropertyRoutineTargets(BuildPropertyRoutineTargets());
            // Debug file numbers are assigned during both lowering and output. Keep those
            // operations interleaved for debug builds, and batch only independent buffers.
            if (debug == null && irRoutineCoordinator.PendingCount > 1 && Environment.ProcessorCount > 1)
                pendingPeepholes = [];
            irRoutineCoordinator.FinalizeRoutines();
            if (pendingPeepholes != null)
            {
                Parallel.ForEach(pendingPeepholes, static routine => routine.Optimize());
                foreach (var routine in pendingPeepholes)
                    routine.WriteRoutine();
                pendingPeepholes = null;
            }

            // finish main file
            writer.WriteLine();
#if DEBUG
            WritePeepholeStats();
#endif
            writer.WriteLine(INDENT + ".INSERT \"{0}\"", streamFactory.GetStringFileName(false));
            writer.WriteLine(INDENT + ".END");
            writer.Close();

            // write data file
            stream = streamFactory.CreateDataStream();
            writer = new StreamWriter(stream);

            writer.WriteLine(INDENT + "; Data to accompany {0}", streamFactory.GetMainFileName(true));

            // assembly constants
            FinishSymbols();

            // impure data
            FinishUnicodeTable();
            FinishGlobals();
            FinishObjects();
            FinishImpureTables();

            // pure data
            writer.WriteLine();
            writer.WriteLine("IMPURE::");   // sic

            FinishPureTables();
            FinishSyntax();

            // end of resident memory
            writer.WriteLine();
            writer.WriteLine("ENDLOD::");

            // debug records
            if (debug != null)
            {
                foreach (var pair in from p in debug.Files
                                     orderby p.Value
                                     select p)
                {
                    writer.WriteLine(INDENT + ".DEBUG-FILE {0},\"{1}\",\"{2}\"",
                        pair.Value,
                        Path.GetFileNameWithoutExtension(pair.Key),
                        Path.GetFullPath(pair.Key));
                }

                foreach (string name in from f in flags.Keys orderby f select f)
                    writer.WriteLine(INDENT + ".DEBUG-ATTR {0},\"{0}\"", name);
                foreach (string name in from p in props.Keys orderby p select p)
                    writer.WriteLine(INDENT + ".DEBUG-PROP {0},\"{0}\"", name);
                foreach (string name in from g in globals orderby g.Name select g.Name)
                    writer.WriteLine(INDENT + ".DEBUG-GLOBAL {0},\"{0}\"", name);
                foreach (string name in from t in impureTables.Concat(pureTables)
                                        orderby t.Name
                                        select t.Name)
                    writer.WriteLine(INDENT + ".DEBUG-ARRAY {0},\"{0}\"", name);
                foreach (string line in debug.StoredLines)
                    writer.WriteLine(INDENT + line);
            }

            // end of data file
            writer.WriteLine(INDENT + ".ENDI");
            writer.Close();

            // write strings file
            stream = streamFactory.CreateStringStream();
            writer = new StreamWriter(stream);

            writer.WriteLine(INDENT + "; Strings to accompany {0}", streamFactory.GetMainFileName(true));

            FinishStrings();

            writer.WriteLine(INDENT + ".ENDI");
            writer.Close();

            // write frequent words file if necessary
            if (abbrevs != null)
            {
                stream = streamFactory.CreateFrequentWordsStream();
                writer = new StreamWriter(stream);

                const int maxAbbrevs = 96;
                writer.WriteLine(INDENT + "; Frequent words file for {0}", streamFactory.GetMainFileName(true));
                writer.WriteLine();
                int num = 1, totalSavings = 0;
                foreach (var r in abbrevs.GetResults(maxAbbrevs))
                {
                    writer.WriteLine(INDENT + ".FSTR FSTR?{0},\"{1}\"\t\t; {2}x, saved {3}",
                        num++, SanitizeString(r.Text), r.Count, r.Score);
                    totalSavings += r.Score;
                }

                if (num < maxAbbrevs)
                    writer.WriteLine(INDENT + ".FSTR FSTR?DUMMY,\"\"");
                writer.WriteLine("WORDS::");
                for (int i = 1; i < num; i++)
                    writer.WriteLine(INDENT + "FSTR?{0}", i);
                for (int i = num; i <= maxAbbrevs; i++)
                    writer.WriteLine(INDENT + "FSTR?DUMMY");

                writer.WriteLine();
                writer.WriteLine(INDENT + ".ENDI");

                writer.WriteLine(INDENT + "; Total savings: {0} Z-chars (~{1} bytes)",
                    totalSavings, totalSavings * 2 / 3);

                writer.Close();
            }

            // done
            writer.Close();
            stream.Close();
        }

        void FinishSymbols()
        {
            writer.WriteLine();

            if (zversion >= 5)
                writer.WriteLine(INDENT + "FLAGS=0");

            ushort flags2 = 0;
            bool defineExtab = true, defineTchars = true, defineChrset = false, defineStart = false;

            if (zversion >= 5)
            {
                var v5Options = (GameOptions.V5Plus)options;
                if (v5Options.DisplayOps)
                {
                    flags2 |= 8;
                }
                if (v5Options.Undo)
                {
                    flags2 |= 16;
                }
                if (v5Options.Mouse)
                {
                    flags2 |= 32;
                }
                if (v5Options.Color)
                {
                    flags2 |= 64;
                }
                if (v5Options.SoundEffects)
                {
                    flags2 |= 128;
                }
                defineExtab = v5Options.HeaderExtensionTable == null;
                defineTchars = !symbols.ContainsKey("TCHARS");
                defineChrset = v5Options.Charset0 == null && v5Options.Charset1 == null && v5Options.Charset2 == null;

                if (zversion == 6)
                {
                    var v6Options = (GameOptions.V6)options;
                    if (v6Options.Menus)
                    {
                        flags2 |= 256;
                    }
                    defineStart = true;
                }
            }

            writer.WriteLine(INDENT + "FLAGS2={0}", flags2);

            if (defineExtab)
                writer.WriteLine(INDENT + "EXTAB=0");
            if (defineTchars)
                writer.WriteLine(INDENT + "TCHARS=0");
            if (defineChrset)
                writer.WriteLine(INDENT + "CHRSET=0");
            if (defineStart)
                writer.WriteLine(INDENT + "START=" + entryRoutine);

            // flags
            if (flags.Count > 0)
                writer.WriteLine();
            foreach (var pair in from fp in flags
                                 orderby fp.Value.Number
                                 select fp)
            {
                writer.WriteLine(INDENT + "{0}={1}", pair.Key, pair.Value.Number);
                writer.WriteLine(INDENT + "FX?{0}={1}",
                    pair.Key,
                    1 << (15 - (pair.Value.Number % 16)));
            }

            // properties
            if (props.Count > 0)
                writer.WriteLine();
            foreach (var pair in from pp in props
                                 orderby pp.Value.Number
                                 select pp)
                writer.WriteLine(INDENT + "{0}={1}", pair.Key, pair.Value.Number);

            // pending Unicode characters
            if (unicodeCharPool.Count > 0)
            {
                writer.WriteLine();
                foreach (var pair in unicodeCharPool.OrderBy(kvp => kvp.Value.ToString(), StringComparer.Ordinal))
                {
                    writer.WriteLine(INDENT + "{0}={1}", pair.Value, ResolveUnicodeCharValue(pair.Key));
                }
            }

            // constants
            if (constants.Count > 0)
                writer.WriteLine();
            foreach (var pair in from cp in constants
                                 orderby cp.Key
                                 select cp)
            {
                writer.WriteLine(INDENT + "{0}={1}", pair.Key, pair.Value.StripIndirect());
            }

            // release number
            if (zversion >= 5 && !constants.ContainsKey("RELEASEID"))
            {
                var value = constants.ContainsKey("ZORKID") ? "ZORKID" : "0";
                writer.WriteLine(INDENT + "RELEASEID={0}", value);
            }
        }

        int ResolveUnicodeCharValue(char value)
        {
            if (unicodeTranslationTableEntries is { Count: > 0 })
            {
                var index = unicodeTranslationTableEntries.IndexOf(value);
                if (index >= 0)
                    return 155 + index;
            }

            return UnicodeTranslation.ToZscii(value);
        }

        void FinishObjects()
        {
            writer.WriteLine();
            writer.WriteLine("OBJECT:: .TABLE");

            // property defaults
            var propNums = Enumerable.Range(1, MaxProperties);
            var propDefaults = from num in propNums
                               join p in props on num equals p.Value.Number into propGroup
                               from prop in propGroup.DefaultIfEmpty()
                               let name = prop.Key
                               let def = prop.Value?.DefaultValue?.StripIndirect()
                               select new { num, name, def };

            foreach (var row in propDefaults)
            {
                if (row.name != null)
                    writer.WriteLine(INDENT + "; {0}", row.name);
                else
                    writer.WriteLine(INDENT + "; Unused property #{0}", row.num);

                writer.WriteLine(INDENT + ".WORD {0}", (object?)row.def ?? "0");
            }

            // object structures
            if (objects.Count > 0)
                writer.WriteLine();

            foreach (var ob in objects)
            {
                writer.WriteLine(INDENT + ".OBJECT {0},{1},{2}{3},{4},{5},{6},{7}",
                    ob.SymbolicName,
                    ob.Flags1,
                    ob.Flags2,
                    (zversion < 4) ? "" : "," + ob.Flags3,
                    (object?)ob.Parent ?? "0",
                    (object?)ob.Sibling ?? "0",
                    (object?)ob.Child ?? "0",
                    "?PTBL?" + ob.SymbolicName);
            }

            writer.WriteLine(INDENT + ".ENDT");

            // property tables
            foreach (var ob in objects)
            {
                abbrevs?.AddText(ob.DescriptiveName);

                writer.WriteLine();
                writer.WriteLine("?PTBL?{0}:: .TABLE", ob.SymbolicName);
                ob.WriteProperties(writer);
                writer.WriteLine(INDENT + ".ENDT");
            }
        }

        void MoveGlobal(string name, int index)
        {
            var curIndex = globals.FindIndex(g => g.Name == name);
            if (curIndex >= 0 && curIndex != index)
            {
                var gb = globals[curIndex];
                globals.RemoveAt(curIndex);
                globals.Insert(index, gb);
            }
        }

        void FinishGlobals()
        {
            writer.WriteLine();
            writer.WriteLine("GLOBAL:: .TABLE");

            // V3 needs HERE, SCORE, and MOVES to be first
            if (zversion < 4)
            {
                MoveGlobal("HERE", 0);
                MoveGlobal("SCORE", 1);
                MoveGlobal("MOVES", 2);
            }

            // global variables
            foreach (var gb in globals)
                writer.WriteLine(INDENT + ".GVAR {0}={1}", gb.Name, (object?)gb.DefaultValue?.StripIndirect() ?? "0");

            writer.WriteLine(INDENT + ".ENDT");
        }

        void FinishUnicodeTable()
        {
            // this has to be encountered by ZAPF before any encoded text, including object names
            if (unicodeTranslationTableEntries is { Count: > 0 })
            {
                writer.WriteLine();
                var totalSize = 1 + unicodeTranslationTableEntries.Count * 2;
                writer.WriteLine("{0}:: .TABLE {1}", unicodeTranslationTableName, totalSize);
                writer.WriteLine(INDENT + ".BYTE {0}", unicodeTranslationTableEntries.Count);
                foreach (var entry in unicodeTranslationTableEntries)
                    writer.WriteLine(INDENT + $".UNICHR \"U+{entry:X4}\"");
                writer.WriteLine(INDENT + ".ENDT");
            }
        }

        void FinishImpureTables()
        {
            // impure user tables
            foreach (var tb in impureTables)
            {
                writer.WriteLine();
                writer.WriteLine("{0}:: .TABLE {1}", tb.Name, tb.Size);
                tb.WriteTo(writer);
                writer.WriteLine(INDENT + ".ENDT");
            }
        }

        void FinishSyntax()
        {
            // vocabulary table
            writer.WriteLine();
            writer.WriteLine("VOCAB:: .TABLE");

            if (siBreaks.Count > 255)
                throw new InvalidOperationException("Too many self-inserting breaks");

            writer.WriteLine(INDENT + ".BYTE {0}", siBreaks.Count);
            foreach (char c in siBreaks)
            {
                if ((byte)c != c)
                {
                    throw new InvalidOperationException(
                        $"Self-inserting break character out of range (${(ushort)c:x4})");
                }

                writer.WriteLine(INDENT + ".BYTE {0}", (byte)c);
            }

            if (vocabulary.Count == 0)
            {
                writer.WriteLine(INDENT + ".BYTE 7");
                writer.WriteLine(INDENT + ".WORD 0");
            }
            else
            {
                int zwordBytes = zversion < 4 ? 4 : 6;
                int dataBytes = vocabulary[0].Size;

                writer.WriteLine(INDENT + ".BYTE {0}", zwordBytes + dataBytes);
                writer.WriteLine(INDENT + ".WORD {0}", vocabulary.Count);

                writer.WriteLine(INDENT + ".VOCBEG {0},{1}", zwordBytes + dataBytes, zwordBytes);
                vocabulary.Sort((a, b) => string.CompareOrdinal(a.Word, b.Word));
                foreach (var wb in vocabulary)
                {
                    writer.WriteLine("{0}:: .ZWORD \"{1}\"", wb.Name, SanitizeString(wb.Word));
                    wb.WriteTo(writer);
                }
                writer.WriteLine(INDENT + ".VOCEND");
            }

            writer.WriteLine(INDENT + ".ENDT");
        }

        void FinishPureTables()
        {
            if (zversion >= 5)
            {
                var v5Options = (GameOptions.V5Plus)options;
                if (v5Options.Charset0 != null || v5Options.Charset1 != null || v5Options.Charset2 != null)
                {
                    writer.WriteLine();
                    writer.WriteLine("CHRSET:: .TABLE 78");
                    writer.WriteLine(INDENT + ".BYTE {0}", ExpandChrSet(v5Options.Charset0));
                    writer.WriteLine(INDENT + ".BYTE {0}", ExpandChrSet(v5Options.Charset1));
                    writer.WriteLine(INDENT + ".BYTE {0}", ExpandChrSet(v5Options.Charset2));
                    writer.WriteLine(INDENT + ".ENDT");
                }
            }

            // pure user tables
            foreach (var tb in pureTables)
            {
                writer.WriteLine();
                writer.WriteLine("{0}:: .TABLE {1}", tb.Name, tb.Size);
                tb.WriteTo(writer);
                writer.WriteLine(INDENT + ".ENDT");
            }
        }

        void FinishStrings()
        {
            // strings
            if (stringPool.Count > 0)
                writer.WriteLine();

            foreach (var (text, symbol) in stringPool.OrderBy(p => p.Key))
            {
                abbrevs?.AddText(text);
                writer.WriteLine(INDENT + ".GSTR {0},\"{1}\"", symbol, SanitizeString(text));
            }
        }

        internal void WriteOutput(string str)
        {
            writer.WriteLine(str);
        }

#if DEBUG
        internal void RecordPeepholeStats(IEnumerable<PeepholeOptimizationStat> stats)
        {
            foreach (var stat in stats)
            {
                if (stat.Applications == 0)
                    continue;

                if (peepholeStats.TryGetValue(stat.Name, out var aggregate))
                {
                    peepholeStats[stat.Name] = (
                        aggregate.Applications + stat.Applications,
                        aggregate.InstructionsSaved + stat.InstructionsSaved);
                }
                else
                {
                    peepholeStats.Add(stat.Name, (stat.Applications, stat.InstructionsSaved));
                }
            }
        }

        void WritePeepholeStats()
        {
            WriteCompilerOptimizationStats();
            irRoutineCoordinator.WriteOptimizationStatistics(writer, INDENT);

            if (peepholeStats.Count == 0)
                return;

            writer.WriteLine(INDENT + "; Peephole optimization statistics (debug build)");

            foreach (var entry in peepholeStats
                     .OrderByDescending(static e => e.Value.InstructionsSaved)
                     .ThenBy(static e => e.Key, StringComparer.Ordinal))
            {
                var name = entry.Key;
                var (applications, saved) = entry.Value;
                var instructionWord = saved == 1 ? "instruction" : "instructions";
                writer.WriteLine(INDENT + $";   {name}: applied {applications}x, saved {saved} {instructionWord}");
            }

            writer.WriteLine();
        }

        void WriteCompilerOptimizationStats()
        {
            if (compilerOptimizationStats.Count == 0)
                return;

            writer.WriteLine(INDENT + "; Compiler optimization statistics (debug build)");
            foreach (var entry in compilerOptimizationStats.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
                writer.WriteLine(INDENT + $";   {entry.Key}: {entry.Value}");
            writer.WriteLine();
        }
#endif

        private IReadOnlyDictionary<object, IReadOnlySet<IrRoutineEffectSummary>> BuildPropertyRoutineTargets()
        {
            var result = new Dictionary<object, IReadOnlySet<IrRoutineEffectSummary>>();
            var propertyValues = objects.SelectMany(obj => obj.GetScalarProperties()
                .Select(entry => (Object: obj, entry.Property, entry.Value))).ToArray();
            foreach (var entry in propertyValues)
            {
                if (entry.Value.StripIndirect() is IrRoutineBuilder routine)
                {
                    result[new IrObjectMemberKey(entry.Object.ToString()!, entry.Property.ToString()!)] =
                        new HashSet<IrRoutineEffectSummary> { routine.EffectSummary };
                }
            }

            foreach (var property in props.Values)
            {
                var values = propertyValues.Where(entry => ReferenceEquals(entry.Property, property))
                    .Select(entry => entry.Value).Append(property.DefaultValue ?? ZERO).ToArray();
                var targets = new HashSet<IrRoutineEffectSummary>();
                var unknown = false;
                foreach (var value in values.Select(value => value.StripIndirect()))
                {
                    if (value is IrRoutineBuilder routine)
                        targets.Add(routine.EffectSummary);
                    else if (value is not INumericOperand { Value: 0 })
                        unknown = true;
                }
                if (!unknown && targets.Count is > 0 and <= 64)
                    result[property.ToString()!] = targets;
            }


            foreach (var table in impureTables.Concat(pureTables))
            {
                var targets = new HashSet<IrRoutineEffectSummary>();
                var unknown = false;
                foreach (var entry in table.GetEntries())
                {
                    if (entry.Operand?.StripIndirect() is IrRoutineBuilder routine)
                    {
                        targets.Add(routine.EffectSummary);
                        result[new IrMemoryIdentity(IrMemoryRegion.Tables, table, entry.Offset, entry.Length)] =
                            new HashSet<IrRoutineEffectSummary> { routine.EffectSummary };
                    }
                    else if (entry.Operand != null || entry.Numeric is not (null or 0))
                        unknown = true;
                }
                if (!unknown && targets.Count is > 0 and <= 64)
                    result[table] = targets;
            }
            return result;
        }
    }
}
