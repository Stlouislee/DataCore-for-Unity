#pragma warning disable CS0618 // legacy API (obsolete since 0.12.0) used by legacy code
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AroAro.DataCore.Events;
using UnityEngine;

namespace AroAro.DataCore.Import
{
    /// <summary>
    /// Utility for importing CSV data into ITabularDataset
    /// </summary>
    public static class CsvImporter
    {
        /// <summary>
        /// 解析 CSV 文本并导入到现有的表格数据集中
        /// </summary>
        /// <param name="csvText">CSV 文本内容</param>
        /// <param name="tabular">目标表格数据集</param>
        /// <param name="hasHeader">是否包含表头</param>
        /// <param name="delimiter">分隔符</param>
        public static void ImportToTabular(string csvText, ITabularDataset tabular, bool hasHeader = true, char delimiter = ',')
        {
            if (string.IsNullOrWhiteSpace(csvText))
            {
                Debug.LogError("CSV text is empty");
                return;
            }

            var rows = CsvParser.ParseAll(csvText, delimiter);
            if (rows.Count < (hasHeader ? 2 : 1))
            {
                Debug.LogError("CSV must have at least one data row");
                return;
            }

            int dataStartIndex = hasHeader ? 1 : 0;
            string[] headers;

            if (hasHeader)
            {
                headers = rows[0].ToArray();
            }
            else
            {
                headers = new string[rows[0].Count];
                for (int i = 0; i < rows[0].Count; i++)
                {
                    headers[i] = $"Column{i + 1}";
                }
            }

            var columnData = new Dictionary<string, List<string>>();
            foreach (var header in headers)
            {
                columnData[header] = new List<string>();
            }

            // 读取数据
            for (int i = dataStartIndex; i < rows.Count; i++)
            {
                var values = rows[i];

                for (int j = 0; j < headers.Length; j++)
                {
                    string val = (j < values.Count) ? values[j] : "";
                    columnData[headers[j]].Add(val);
                }
            }

            // 推断类型并添加列
            foreach (var header in headers)
            {
                var rawValues = columnData[header];
                ColumnTypeVote vote = ColumnTypeInference.Analyse(rawValues);

                // TabularData stores a number or text, so Boolean and DateTime columns are kept as
                // text here rather than claimed as a type this backend cannot round-trip.
                string note = vote.IsLossy
                    ? vote.DescribeLoss(header)
                    : vote.DescribeSuggestion(header);
                if (note != null)
                {
                    Debug.LogWarning($"[DataCore] {note}");
                }

                if (vote.Type == ColumnType.Numeric)
                {
                    tabular.AddNumericColumn(header, ToNumbers(rawValues));
                }
                else
                {
                    tabular.AddStringColumn(header, rawValues.ToArray());
                }
            }
        }

        /// <summary>
        /// 从 CSV 文件解析数据并创建新的表格数据集（使用 DataCoreStore，会触发事件）
        /// </summary>
        public static ITabularDataset ImportFromFile(DataCoreStore store, string csvPath, string datasetName, bool hasHeader = true, char delimiter = ',', Encoding encoding = null)
        {
            if (!File.Exists(csvPath))
            {
                Debug.LogError($"CSV file not found: {csvPath}");
                return null;
            }

            using var reader = encoding != null
                ? new StreamReader(csvPath, encoding)
                : new StreamReader(csvPath, detectEncodingFromByteOrderMarks: true);
            var csvText = reader.ReadToEnd();
            var result = store.UnderlyingStore.ExecuteInTransaction(() =>
            {
                var tabular = store.CreateTabular(datasetName);
                tabular.ImportFromCsv(csvText, hasHeader, delimiter);
                return tabular;
            });
            DataCoreEventManager.RaiseDatasetImportCompleted(result);
            return result;
        }

        /// <summary>
        /// 从 CSV 文件解析数据并创建新的表格数据集（底层 IDataStore，不触发事件）
        /// </summary>
        public static ITabularDataset ImportFromFile(IDataStore store, string csvPath, string datasetName, bool hasHeader = true, char delimiter = ',', Encoding encoding = null)
        {
            if (!File.Exists(csvPath))
            {
                Debug.LogError($"CSV file not found: {csvPath}");
                return null;
            }

            using var reader = encoding != null
                ? new StreamReader(csvPath, encoding)
                : new StreamReader(csvPath, detectEncodingFromByteOrderMarks: true);
            var csvText = reader.ReadToEnd();
            return store.ExecuteInTransaction(() =>
            {
                var tabular = store.CreateTabular(datasetName);
                tabular.ImportFromCsv(csvText, hasHeader, delimiter);
                return tabular;
            });
        }

        /// <summary>
        /// 从 CSV 文本解析数据并创建新的表格数据集
        /// </summary>
        /// <param name="store">数据存储</param>
        /// <param name="csvText">CSV 文本内容</param>
        /// <param name="datasetName">数据集名称</param>
        /// <param name="hasHeader">是否包含表头</param>
        /// <param name="delimiter">分隔符</param>
        /// <returns>创建的表格数据集</returns>
        public static ITabularDataset ImportFromText(IDataStore store, string csvText, string datasetName, bool hasHeader = true, char delimiter = ',')
        {
            return store.ExecuteInTransaction(() =>
            {
                var tabular = store.CreateTabular(datasetName);
                tabular.ImportFromCsv(csvText, hasHeader, delimiter);
                return tabular;
            });
        }

        /// <summary>
        /// 使用 DataCoreStore 从 CSV 文本创建表格数据集（会触发 DatasetCreated 事件）
        /// </summary>
        public static ITabularDataset ImportFromText(DataCoreStore store, string csvText, string datasetName, bool hasHeader = true, char delimiter = ',')
        {
            var result = store.UnderlyingStore.ExecuteInTransaction(() =>
            {
                var tabular = store.CreateTabular(datasetName);
                tabular.ImportFromCsv(csvText, hasHeader, delimiter);
                return tabular;
            });
            DataCoreEventManager.RaiseDatasetImportCompleted(result);
            return result;
        }

        /// <summary>
        /// Imports a file the user picked, wherever the platform put it.
        /// </summary>
        /// <remarks>
        /// The entry point for an interactive import: it accepts a content URI as readily as a
        /// path, guesses the delimiter and the dataset name, and reports failure through
        /// <paramref name="error"/> instead of the console, so the caller can put it on screen.
        /// </remarks>
        /// <param name="store">Store to create the dataset in.</param>
        /// <param name="location">A file path, or a <c>content://</c> URI from the system picker.</param>
        /// <param name="error">Why the import failed, when it did.</param>
        /// <param name="datasetName">Name for the new dataset, or null to derive one from the file.</param>
        /// <param name="hasHeader">Whether the first row names the columns.</param>
        /// <param name="delimiter">Field separator, or <c>'\0'</c> to detect it.</param>
        /// <returns>The new dataset, or null on failure.</returns>
        public static ITabularDataset ImportPicked(
            DataCoreStore store,
            string location,
            out string error,
            string datasetName = null,
            bool hasHeader = true,
            char delimiter = '\0')
        {
            error = null;

            if (store == null)
            {
                error = "No data store is available.";
                return null;
            }

            if (!PlatformFile.TryReadAllText(location, out string csvText, out error))
            {
                return null;
            }

            if (delimiter == '\0')
            {
                delimiter = SniffDelimiter(csvText);
            }

            string name = string.IsNullOrWhiteSpace(datasetName)
                ? SuggestDatasetName(store, PlatformFile.DisplayName(location))
                : datasetName;

            try
            {
                return ImportFromText(store, csvText, name, hasHeader, delimiter);
            }
            catch (Exception ex)
            {
                error = $"Could not import '{PlatformFile.DisplayName(location)}': {ex.Message}";
                return null;
            }
        }

        /// <summary>
        /// Guesses which character separates the fields.
        /// </summary>
        /// <remarks>
        /// Worth doing rather than assuming a comma: a spreadsheet exported in a locale that uses
        /// the comma as its decimal separator writes semicolons instead, and reading such a file as
        /// comma-separated produces one wrong column rather than a visible failure. The header is
        /// judged because it is the row most likely to be free of embedded separators.
        /// </remarks>
        public static char SniffDelimiter(string csvText)
        {
            if (string.IsNullOrEmpty(csvText))
            {
                return ',';
            }

            int end = csvText.IndexOf('\n');
            string header = end < 0 ? csvText : csvText.Substring(0, end);

            char best = ',';
            int bestCount = 0;

            foreach (char candidate in new[] { ',', ';', '\t', '|' })
            {
                int count = 0;
                bool quoted = false;

                foreach (char c in header)
                {
                    if (c == '"')
                    {
                        quoted = !quoted;
                    }
                    else if (c == candidate && !quoted)
                    {
                        count++;
                    }
                }

                if (count > bestCount)
                {
                    best = candidate;
                    bestCount = count;
                }
            }

            return best;
        }

        /// <summary>
        /// Turns a file name into a dataset name that is not already taken.
        /// </summary>
        public static string SuggestDatasetName(DataCoreStore store, string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(stem))
            {
                stem = "Imported data";
            }

            if (store == null || !store.HasDataset(stem))
            {
                return stem;
            }

            // Importing the same file twice is a normal thing to do — usually to compare a revised
            // export against the one already loaded — so the second one is numbered rather than
            // refused or silently overwritten.
            for (int suffix = 2; suffix < 1000; suffix++)
            {
                string candidate = $"{stem} {suffix}";
                if (!store.HasDataset(candidate))
                {
                    return candidate;
                }
            }

            return stem;
        }

        /// <summary>
        /// Converts a column already typed as numeric, storing anything unreadable as missing.
        /// </summary>
        /// <remarks>
        /// This replaced a local all-or-nothing rule: a single "N/A" anywhere in the column demoted
        /// the whole thing to text, which then made every measure over it unusable. The decision of
        /// whether the column *is* numeric now belongs to <see cref="ColumnTypeInference"/>, which
        /// tolerates a few strays and reports them; this method only carries out that decision.
        /// </remarks>
        private static double[] ToNumbers(List<string> values)
        {
            var numbers = new double[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                numbers[i] = ColumnTypeInference.TryParseNumber(values[i], out double d)
                    ? d
                    : MissingValue.Numeric;
            }

            return numbers;
        }
    }
}
