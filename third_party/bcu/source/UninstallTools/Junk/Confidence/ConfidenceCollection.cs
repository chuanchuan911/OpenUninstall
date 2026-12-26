/*
    Copyright (c) 2017 Marcin Szeniak (https://github.com/Klocman/)
    Apache License Version 2.0
    Modified by OpenUninstall (2026): deduplicate evidence and enforce risk vetoes before grading.
*/

using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace UninstallTools.Junk.Confidence
{
    public sealed class ConfidenceCollection : IEnumerable<ConfidenceRecord>
    {
        private readonly List<ConfidenceRecord> _items = new();

        internal ConfidenceCollection()
        {
        }

        public bool IsEmpty => _items.Count == 0;

        public IEnumerable<ConfidenceRecord> ConfidenceParts => _items;

        public ConfidenceLevel GetConfidence()
        {
            if (_items.Count < 1)
                return ConfidenceLevel.Unknown;

            var result = GetRawConfidence();

            if (result < 0 || _items.Contains(ConfidenceRecords.DirectoryStillUsed) ||
                _items.Contains(ConfidenceRecords.UsedBySimilarNamedApp) ||
                _items.Contains(ConfidenceRecords.IsStoreApp) ||
                _items.Contains(ConfidenceRecords.PublisherIsStillUsed) ||
                _items.Contains(ConfidenceRecords.ProgramNameIsStillUsed))
                return ConfidenceLevel.Bad;
            // Names, directory shape and numeric bonuses alone cannot prove ownership.
            if (result < 2 || (!_items.Contains(ConfidenceRecords.ExplicitConnection) &&
                               !_items.Contains(ConfidenceRecords.IsUninstallerRegistryKey)) ||
                _items.Contains(ConfidenceRecords.ManualReview) ||
                _items.Contains(ConfidenceRecords.QuestionableDirectoryName) ||
                _items.Contains(ConfidenceRecords.ItemNameEqualsCompanyName) ||
                _items.Contains(ConfidenceRecords.CompanyNameDidNotMatch) ||
                _items.Contains(ConfidenceRecords.ProductNameDodgyMatch))
                return ConfidenceLevel.Questionable;
            if (result < 5)
                return ConfidenceLevel.Good;
            return ConfidenceLevel.VeryGood;
        }

        // Returns a number representing the confidence. 0 is a mid-point.
        public int GetRawConfidence()
        {
            var result = 0;
            _items.ForEach(x => result += x.Change);
            return result;
        }

        public string GetWorstOffender()
        {
            return _items.MinBy(x => x.Change)?.Reason ?? string.Empty;
        }

        internal void Add(int value)
        {
            Add(new ConfidenceRecord(value));
        }

        internal void Add(ConfidenceRecord value)
        {
            if (value != null && !_items.Contains(value)) _items.Add(value);
        }

        internal void AddRange(IEnumerable<ConfidenceRecord> values)
        {
            foreach (var value in values) Add(value);
        }

        public IEnumerator<ConfidenceRecord> GetEnumerator()
        {
            return _items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return ((IEnumerable) _items).GetEnumerator();
        }
    }
}
