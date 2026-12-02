using System;
using System.Text;

namespace CoreAI.Ai
{
    /// <summary>Separates inline reasoning from visible text while preserving Markdown code.</summary>
    public sealed class ThinkBlockStreamFilter
    {
        private const string OpenTag = "<think>";
        private const string CloseTag = "</think>";

        private readonly bool _allowOrphanClose;
        private readonly StringBuilder _prefix = new();
        private string _tag = "";
        private bool _insideThink;
        private bool _prefixResolved;
        private int _codeTicks;
        private int _tickRun;

        /// <summary>
        /// Creates a filter. For dialects with an implicit opening tag, the initial text stays pending until
        /// an opening tag, a closing tag or the end of the response determines its channel.
        /// </summary>
        public ThinkBlockStreamFilter(bool allowOrphanClose = true)
        {
            _allowOrphanClose = allowOrphanClose;
            Reset();
        }

        /// <summary>Receives the spans that belong to hidden reasoning.</summary>
        public Action<string> ReasoningSink { get; set; }

        /// <summary>Clears the current message and restores the configured dialect.</summary>
        public void Reset()
        {
            _prefix.Clear();
            _tag = "";
            _insideThink = false;
            _prefixResolved = !_allowOrphanClose;
            _codeTicks = 0;
            _tickRun = 0;
        }

        /// <summary>Returns the visible text whose channel has been determined.</summary>
        public string ProcessChunk(string chunk)
        {
            if (string.IsNullOrEmpty(value: chunk)) return "";
            if (_prefixResolved && !_insideThink && _tag.Length == 0 && _tickRun == 0 &&
                chunk.IndexOf(value: '<') < 0 && chunk.IndexOf(value: '`') < 0)
                return chunk;

            StringBuilder visible = new();
            StringBuilder hidden = new();
            for (int i = 0; i < chunk.Length; i++)
            {
                char ch = chunk[index: i];
                if (_tag.Length > 0)
                {
                    string candidate = _tag + ch;
                    bool opens = !_insideThink && OpenTag.StartsWith(value: candidate,
                        comparisonType: StringComparison.OrdinalIgnoreCase);
                    bool closes = CloseTag.StartsWith(value: candidate, comparisonType: StringComparison.OrdinalIgnoreCase);
                    if (opens || closes)
                    {
                        _tag = candidate;
                        if ((opens && candidate.Length == OpenTag.Length) ||
                            (closes && candidate.Length == CloseTag.Length))
                        {
                            if (!_prefixResolved)
                            {
                                if (opens) visible.Append(value: _prefix);
                                else hidden.Append(value: _prefix);
                                _prefix.Clear();
                                _prefixResolved = true;
                            }

                            _insideThink = opens;
                            _tag = "";
                        }
                        continue;
                    }

                    Destination(visible: visible, hidden: hidden).Append(value: _tag);
                    _tag = "";
                }

                if (!_insideThink && ch == '`')
                {
                    _tickRun++;
                    Destination(visible: visible, hidden: hidden).Append(value: ch);
                    continue;
                }

                if (_tickRun > 0)
                {
                    if (_codeTicks == 0) _codeTicks = _tickRun;
                    else if (_tickRun == _codeTicks || (_codeTicks >= 3 && _tickRun >= _codeTicks))
                        _codeTicks = 0;
                    _tickRun = 0;
                }

                if (ch == '<' && _codeTicks == 0) _tag = "<";
                else Destination(visible: visible, hidden: hidden).Append(value: ch);
            }

            if (hidden.Length > 0) ReasoningSink?.Invoke(obj: hidden.ToString());
            return visible.ToString();
        }

        /// <summary>Returns undecided text as visible at EOF, or sends it to the reasoning channel inside a block.</summary>
        public string Flush()
        {
            string tail = _prefix.ToString() + _tag;
            bool hidden = _insideThink;
            Reset();
            if (!hidden) return tail;
            if (tail.Length > 0) ReasoningSink?.Invoke(obj: tail);
            return "";
        }

        private StringBuilder Destination(StringBuilder visible, StringBuilder hidden)
        {
            if (_insideThink) return hidden;
            return _prefixResolved ? visible : _prefix;
        }
    }
}
