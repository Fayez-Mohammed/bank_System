using CsvHelper;
using CsvHelper.Configuration;
using ExcelDataReader;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Bank.Services.Helpers
{
    public sealed record ExcelSheetInfo(
        int Index, string Name, int RowCount, List<string?> Headers, List<List<string?>> SampleRows, int HeaderRowIndex);

    public sealed record ExcelSheetData(int Index, string Name, List<List<string?>> Rows);

    public static class ExcelSheetReader
    {
        private const int MaxSampleRows = 5;
        private const int MaxHeaderScanRows = 30;
        private const int MaxBufferedRows = MaxHeaderScanRows + MaxSampleRows + 1;

        private static bool IsSheetHidden(IExcelDataReader reader) =>
            string.Equals(reader.VisibleState, "hidden", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(reader.VisibleState, "veryhidden", StringComparison.OrdinalIgnoreCase);

        private static bool HasRowValue(IExcelDataReader reader)
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.GetValue(i);
                if (value is not null && (value is not string text || !string.IsNullOrWhiteSpace(text)))
                    return true;
            }
            return false;
        }

        /// <summary>بيرجّع أسامي الـ Sheets وعدد صفوفها، ويكتشف صف الهيدر الحقيقي (مش بالضرورة أول صف)
        /// مع عينة صغيرة من صفوف الداتا اللي بعده (لاقتراح عمود اللوحة/الأعمدة الافتراضية).</summary>
        public static List<ExcelSheetInfo> GetSheetsInfo(Stream stream, string extension, string? password)
        {
            if (extension == ".csv")
            {
                var config = new CsvConfiguration(CultureInfo.InvariantCulture)
                {
                    HasHeaderRecord = false,
                    MissingFieldFound = null,
                    BadDataFound = null
                    
                };
                using var textReader = new StreamReader(stream);
                using var csv = new CsvReader(textReader, config);

                var buffered = new List<List<string?>>();
                var rowCount = 0;

                while (csv.Read())
                {
                    var record = csv.Parser.Record;
                    var hasValue = record is not null && record.Any(v => !string.IsNullOrWhiteSpace(v));

                    if (buffered.Count < MaxBufferedRows)
                    {
                        buffered.Add(record?.Select(v => (string?)v?.Trim()).ToList() ?? new List<string?>());
                    }

                    if (hasValue) rowCount++;
                }

                if (rowCount < 2) return [];

                var headerRowIndex = ReferralHeaderRowDetector.Detect(buffered);
                var headers = headerRowIndex < buffered.Count ? buffered[headerRowIndex] : new List<string?>();
                var sampleRows = buffered.Skip(headerRowIndex + 1).Take(MaxSampleRows).ToList();

                return new List<ExcelSheetInfo> { new(0, "CSV", rowCount, headers, sampleRows, headerRowIndex) };
            }

            var result = new List<ExcelSheetInfo>();
            var readerConfig = new ExcelReaderConfiguration
            {
                Password = password
            };

            using var reader = ExcelReaderFactory.CreateReader(stream, readerConfig);
            var sheetIndex = 0;

            do
            {
                var index = sheetIndex++;
                if (IsSheetHidden(reader)) continue;

                var buffered = new List<List<string?>>();
                var rowCount = 0;

                while (reader.Read())
                {
                    if (buffered.Count >= MaxBufferedRows)
                    {
                        if (HasRowValue(reader)) rowCount++;
                        continue;
                    }

                    var hasValue = false;
                    var row = new List<string?>(reader.FieldCount);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var text = reader.GetValue(i)?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text)) hasValue = true;
                        row.Add(text);
                    }

                    buffered.Add(row);
                    if (hasValue) rowCount++;
                }

                // A header and at least one data row are required, regardless of formatting.
                if (rowCount < 2) continue;

                var headerRowIndex = ReferralHeaderRowDetector.Detect(buffered);
                var headers = headerRowIndex < buffered.Count ? buffered[headerRowIndex] : new List<string?>();
                var sampleRows = buffered.Skip(headerRowIndex + 1).Take(MaxSampleRows).ToList();

                result.Add(new ExcelSheetInfo(index, reader.Name, rowCount, headers, sampleRows, headerRowIndex));
            }
            while (reader.NextResult());

            return result;
        }

        /// <summary>بيقرأ محتوى الـ Sheets المختارة بس (أو كلها لو allSheets=true).</summary>
        public static List<ExcelSheetData> ReadSelectedSheets(
            Stream stream, string extension, bool allSheets, List<int>? selectedIndexes, string? password = null)
        {
            if (extension == ".csv")
            {
                using var textReader = new StreamReader(stream);
                var config = new CsvConfiguration(CultureInfo.InvariantCulture)
                {
                    HasHeaderRecord = false,
                    MissingFieldFound = null,
                    BadDataFound = null
                };
                using var csv = new CsvReader(textReader, config);

                var rows = new List<List<string?>>();
                while (csv.Read())
                {
                    var record = csv.Parser.Record;
                    rows.Add(record?.Select(v => (string?)v).ToList() ?? new List<string?>());
                }

                return new List<ExcelSheetData> { new(0, "CSV", rows) };
            }

            var selectedSet = selectedIndexes is null ? null : new HashSet<int>(selectedIndexes);
            var result = new List<ExcelSheetData>();

            var readerConfig = new ExcelReaderConfiguration
            {
                Password = password
            };

            using var reader = ExcelReaderFactory.CreateReader(stream, readerConfig);
            var sheetIndex = 0;

            do
            {
                var index = sheetIndex++;
                if (IsSheetHidden(reader) || (!allSheets && selectedSet?.Contains(index) != true)) continue;

                var rows = new List<List<string?>>();
                var rowCount = 0;
                var rowIndex = -1;
                List<string?>? blankRow = null;
                while (reader.Read())
                {
                    rowIndex++;
                    if (!HasRowValue(reader)) continue;

                    // Keep physical header positions without materializing trailing formatted rows.
                    while (rows.Count < rowIndex)
                        rows.Add(blankRow ??= new List<string?>(new string?[reader.FieldCount]));

                    var row = new List<string?>(reader.FieldCount);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row.Add(reader.GetValue(i)?.ToString()?.Trim());
                    }
                    rows.Add(row);
                    rowCount++;
                }

                if (rowCount >= 2)
                    result.Add(new ExcelSheetData(index, reader.Name, rows));
            }
            while (reader.NextResult());

            return result;
        }
    }
}



//public sealed record ExcelSheetInfo(int Index, string Name, int RowCount);

//public sealed record ExcelSheetData(int Index, string Name, List<List<string?>> Rows);

//public static class ExcelSheetReader
//{
//    /// <summary>بيرجّع أسامي الـ Sheets وعدد صفوفها بس — من غير ما يجهّز محتوى الخلايا (أخف على الذاكرة).</summary>
//    public static List<ExcelSheetInfo> GetSheetsInfo(Stream stream, string extension)
//    {
//        if (extension == ".csv")
//        {
//            using var textReader = new StreamReader(stream);
//            var rowCount = 0;
//            while (textReader.ReadLine() is not null) rowCount++;
//            return new List<ExcelSheetInfo> { new(0, "CSV", rowCount) };
//        }

//        var result = new List<ExcelSheetInfo>();
//        using var reader = ExcelReaderFactory.CreateReader(stream);
//        var sheetIndex = 0;

//        do
//        {
//            var rowCount = 0;
//            while (reader.Read()) rowCount++; // بنعد الصفوف بس من غير قراءة الخلايا
//            result.Add(new ExcelSheetInfo(sheetIndex, reader.Name, rowCount));
//            sheetIndex++;
//        }
//        while (reader.NextResult());

//        return result;
//    }

//    /// <summary>بيقرأ محتوى الـ Sheets المختارة بس (أو كلها لو allSheets=true).</summary>
//    public static List<ExcelSheetData> ReadSelectedSheets(
//        Stream stream, string extension, bool allSheets, List<int>? selectedIndexes)
//    {
//        if (extension == ".csv")
//        {
//            using var textReader = new StreamReader(stream);
//            var config = new CsvConfiguration(CultureInfo.InvariantCulture)
//            {
//                HasHeaderRecord = false,
//                MissingFieldFound = null,
//                BadDataFound = null
//            };
//            using var csv = new CsvReader(textReader, config);

//            var rows = new List<List<string?>>();
//            while (csv.Read())
//            {
//                var record = csv.Parser.Record;
//                rows.Add(record?.Select(v => (string?)v).ToList() ?? new List<string?>());
//            }

//            return new List<ExcelSheetData> { new(0, "CSV", rows) };
//        }

//        var selectedSet = selectedIndexes is null ? null : new HashSet<int>(selectedIndexes);
//        var result = new List<ExcelSheetData>();

//        using var reader = ExcelReaderFactory.CreateReader(stream);
//        var sheetIndex = 0;

//        do
//        {
//            var include = allSheets || (selectedSet?.Contains(sheetIndex) ?? false);
//            if (!include)
//            {
//                sheetIndex++;
//                continue;
//            }

//            var rows = new List<List<string?>>();
//            while (reader.Read())
//            {
//                var row = new List<string?>(reader.FieldCount);
//                for (var i = 0; i < reader.FieldCount; i++)
//                {
//                    row.Add(reader.GetValue(i)?.ToString()?.Trim());
//                }
//                rows.Add(row);
//            }

//            result.Add(new ExcelSheetData(sheetIndex, reader.Name, rows));
//            sheetIndex++;
//        }
//        while (reader.NextResult());

//        return result;
//    }
//}


