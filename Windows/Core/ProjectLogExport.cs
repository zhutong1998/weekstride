using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WeekStride;

// Export the same validated project snapshot in every format, independent of search and role filters.
public sealed class ProjectLogExport
{
    private sealed record Entry(string Start, string End, string Roles, string Body, Step[] Steps, string[] Links);
    private sealed record Step(string Text, string Time);
    private readonly string name;
    private readonly string period;
    private readonly bool chinese;
    private readonly List<Entry> entries = [];
    private string Recorded => chinese ? "记录时间" : "Recorded at";

    public static void Write(Stream output, JsonObject project, DateOnly first, DateOnly last, string format, bool chinese)
    {
        if (first > last) throw new IOException("The start date must not be after the end date.");
        var report = new ProjectLogExport(project, first, last, chinese);
        switch (format)
        {
            case "txt": report.Text(output); break;
            case "docx": report.Word(output); break;
            case "xlsx": report.Excel(output); break;
            default: throw new IOException("Unsupported daily log file format.");
        }
    }

    private ProjectLogExport(JsonObject project, DateOnly first, DateOnly last, bool chinese)
    {
        this.chinese = chinese;
        name = project["name"]!.GetValue<string>();
        period = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (first != last) period += " – " + last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["self"] = chinese ? "我" : "Me" };
        foreach (var member in project["members"]?.AsArray() ?? [])
            members[member!["id"]!.GetValue<string>()] = member["name"]!.GetValue<string>();

        static DateTimeOffset Date(JsonNode value) => LedgerStore.RequireDate(value, "log date").ToLocalTime();
        static string Time(DateTimeOffset value) => value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var rows = (project["logEntries"]?.AsArray() ?? [])
            .Select(item => (Log: item!, End: Date(item!["endedAt"]!)))
            .Where(item =>
            {
                var day = DateOnly.FromDateTime(item.End.DateTime);
                return day >= first && day <= last;
            })
            .OrderBy(item => item.End).ThenBy(item => item.Log["id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (log, end) in rows)
        {
            var roles = log["memberIDs"]!.AsArray().Select(id => members[id!.GetValue<string>()]);
            var steps = log["steps"]!.AsArray().Select((text, i) => new Step(text!.GetValue<string>(),
                log["stepRecordedAt"]?[i] is { } recorded ? Time(Date(recorded)) : "")).ToArray();
            entries.Add(new Entry(log["startedAt"] is { } start ? Time(Date(start)) : "", Time(end),
                string.Join(chinese ? "、" : ", ", roles), log["body"]!.GetValue<string>(), steps,
                log["links"]!.AsArray().Select(link => link!.GetValue<string>()).ToArray()));
        }
    }

    private enum Line { Title, Period, Day, Author, Body, Step, Link }

    private IEnumerable<(Line Kind, string Value)> Lines()
    {
        yield return (Line.Title, name + (chinese ? " · 项目日结记录" : " · Project daily log"));
        yield return (Line.Period, period);
        if (entries.Count == 0)
            yield return (Line.Body, chinese ? "所选日期内没有记录。" : "No entries in this period.");
        string? previous = null;
        foreach (var entry in entries)
        {
            var date = entry.End[..10];
            if (date != previous) yield return (Line.Day, date);
            previous = date;
            var start = entry.Start == "" ? "" : entry.Start + " – ";
            yield return (Line.Author, $"{entry.Roles}   ·   {start}{entry.End}");
            yield return (Line.Body, entry.Body);
            for (var i = 0; i < entry.Steps.Length; i++)
            {
                var step = entry.Steps[i];
                var suffix = step.Time == "" ? "" : $"   [{Recorded}  {step.Time}]";
                yield return (Line.Step, $"{i + 1}. {step.Text}{suffix}");
            }
            foreach (var link in entry.Links) yield return (Line.Link, link);
        }
    }

    private void Text(Stream output)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
        foreach (var (kind, value) in Lines())
        {
            if (kind is Line.Day or Line.Author) writer.WriteLine();
            writer.WriteLine(value);
        }
    }

    private const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static string Xml(string value) => SecurityElement.Escape(
        Regex.Replace(value, @"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]", ""))!;

    private static StreamWriter Part(ZipArchive zip, string path) =>
        new(zip.CreateEntry(path).Open(), new UTF8Encoding(false));

    private static void Relationships(ZipArchive zip, string path, IEnumerable<(string Type, string Target)> items)
    {
        using var writer = Part(zip, path);
        writer.Write("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        var id = 0;
        foreach (var (type, target) in items)
        {
            var external = type == "hyperlink" ? " TargetMode=\"External\"" : "";
            writer.Write($"<Relationship Id=\"rId{++id}\" Type=\"{Office}/{type}\" Target=\"{Xml(target)}\"{external}/>");
        }
        writer.Write("</Relationships>");
    }

    private static void Manifest(ZipArchive zip, params (string Path, string Type)[] parts)
    {
        Relationships(zip, "_rels/.rels", [("officeDocument", parts[0].Path)]);
        using var writer = Part(zip, "[Content_Types].xml");
        writer.Write("""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
            <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
            <Default Extension="xml" ContentType="application/xml"/>
            """);
        foreach (var (path, type) in parts)
            writer.Write($"<Override PartName=\"/{path}\" ContentType=\"application/vnd.openxmlformats-officedocument.{type}+xml\"/>");
        writer.Write("</Types>");
    }

    private void Word(Stream output)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Manifest(zip, ("word/document.xml", "wordprocessingml.document.main"));
        var links = entries.SelectMany(entry => entry.Links).Where(LedgerStore.IsProjectLogLink);
        Relationships(zip, "word/_rels/document.xml.rels", links.Select(url => ("hyperlink", url)));
        using var writer = Part(zip, "word/document.xml");
        writer.Write($"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="{Office}"><w:body>""");
        var linkID = 0;
        foreach (var (kind, value) in Lines())
        {
            var (size, color, bold, before) = kind switch
            {
                Line.Title => (36, "142A45", true, 0),
                Line.Period => (21, "556A82", false, 0),
                Line.Day => (28, "1764B5", true, 260),
                Line.Author => (22, "213B59", true, 140),
                Line.Step => (21, "3D536C", false, 0),
                Line.Link => (20, "1263AC", false, 0),
                _ => (22, "25374B", false, 40)
            };
            writer.Write("<w:p><w:pPr>");
            if (kind is Line.Day or Line.Author) writer.Write("<w:keepNext/>");
            writer.Write($"""<w:spacing w:before="{before}" w:after="90" w:line="302" w:lineRule="auto"/>""");
            if (kind is Line.Step or Line.Link) writer.Write("""<w:ind w:left="320"/>""");
            writer.Write("</w:pPr>");
            var link = kind == Line.Link && LedgerStore.IsProjectLogLink(value);
            if (link) writer.Write($"""<w:hyperlink r:id="rId{++linkID}">""");
            writer.Write("""<w:r><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:eastAsia="Microsoft YaHei"/>""");
            if (bold) writer.Write("<w:b/>");
            writer.Write($"""<w:color w:val="{color}"/><w:sz w:val="{size}"/></w:rPr><w:t xml:space="preserve">""");
            writer.Write(Xml(value).ReplaceLineEndings("\n")
                .Replace("\n", "</w:t><w:br/><w:t xml:space=\"preserve\">")
                .Replace("\t", "</w:t><w:tab/><w:t xml:space=\"preserve\">"));
            writer.Write("</w:t></w:r>");
            if (link) writer.Write("</w:hyperlink>");
            writer.Write("</w:p>");
        }
        writer.Write("""
            <w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1080" w:bottom="1080" w:left="1200" w:right="1200" w:header="500" w:footer="500" w:gutter="0"/></w:sectPr>
            </w:body></w:document>
            """);
    }

    private void Excel(Stream output)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Manifest(zip, ("xl/workbook.xml", "spreadsheetml.sheet.main"), ("xl/styles.xml", "spreadsheetml.styles"),
            ("xl/worksheets/sheet1.xml", "spreadsheetml.worksheet"), ("xl/worksheets/sheet2.xml", "spreadsheetml.worksheet"));
        Relationships(zip, "xl/_rels/workbook.xml.rels", [
            ("worksheet", "worksheets/sheet1.xml"), ("worksheet", "worksheets/sheet2.xml"), ("styles", "styles.xml")]);
        using (var writer = Part(zip, "xl/workbook.xml"))
            writer.Write($"""
                <workbook xmlns="{Spreadsheet}" xmlns:r="{Office}"><sheets>
                <sheet name="{(chinese ? "日结记录" : "Entries")}" sheetId="1" r:id="rId1"/>
                <sheet name="{(chinese ? "步骤" : "Steps")}" sheetId="2" r:id="rId2"/>
                </sheets></workbook>
                """);
        using (var writer = Part(zip, "xl/styles.xml"))
            writer.Write($"""
                <styleSheet xmlns="{Spreadsheet}">
                <fonts count="2"><font><sz val="11"/><color rgb="FF1E344C"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF215589"/><bgColor indexed="64"/></patternFill></fill></fills>
                <borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="2">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf>
                </cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
        Sheet(zip, 1, [9, 22, 23, 23, 28, 66, 43], Rows(false));
        Sheet(zip, 2, [11, 10, 66, 24], Rows(true));
    }

    private IEnumerable<string[]> Rows(bool steps)
    {
        if (steps)
            yield return chinese ? ["记录序号", "步骤序号", "步骤", Recorded] : ["Entry #", "Step #", "Step", Recorded];
        else
            yield return chinese ? ["记录序号", "项目", "开始时间", "结束时间", "项目角色", "日结内容", "相关链接"]
                : ["Entry #", "Project", "Start", "End", "Roles", "Entry", "Links"];
        var id = 0;
        foreach (var entry in entries)
        {
            var number = (++id).ToString(CultureInfo.InvariantCulture);
            if (!steps)
                yield return [number, name, entry.Start, entry.End, entry.Roles, entry.Body, string.Join("\n", entry.Links)];
            else
                for (var i = 0; i < entry.Steps.Length; i++)
                    yield return [number, (i + 1).ToString(CultureInfo.InvariantCulture), entry.Steps[i].Text, entry.Steps[i].Time];
        }
    }

    // Respect both Excel cell limits without splitting surrogate pairs or truncating data.
    private static string[] Chunks(string text)
    {
        var parts = new List<string>();
        int start = 0, breaks = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (i - start + (char.IsHighSurrogate(text[i]) ? 2 : 1) > 32_767 || text[i] == '\n' && breaks >= 253)
            {
                parts.Add(text[start..i]);
                start = i;
                breaks = 0;
            }
            if (text[i] == '\n') breaks++;
        }
        parts.Add(text[start..]);
        return parts.ToArray();
    }

    private void Sheet(ZipArchive zip, int id, int[] widths, IEnumerable<string[]> rows)
    {
        using var writer = Part(zip, $"xl/worksheets/sheet{id}.xml");
        writer.Write($"""
            <worksheet xmlns="{Spreadsheet}"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><cols>
            """);
        for (var col = 1; col <= widths.Length; col++)
            writer.Write($"""<col min="{col}" max="{col}" width="{widths[col - 1]}" customWidth="1"/>""");
        writer.Write("</cols><sheetData>");
        var count = 0;
        foreach (var row in rows)
        {
            var parts = row.Select(Chunks).ToArray();
            var height = parts.Max(values => values.Length);
            for (var line = 0; line < height; line++)
            {
                if (++count > 1_048_576)
                    throw new IOException(chinese ? "记录过多，请缩小导出范围。" : "Too many rows. Select a shorter date range.");
                writer.Write(count == 1 ? """<row r="1" ht="26" customHeight="1">""" : $"<row r=\"{count}\">");
                for (var col = 0; col < parts.Length; col++)
                {
                    if (col != 0 && line >= parts[col].Length) continue;
                    var text = parts[col][col == 0 ? 0 : line];
                    // Use inert inline strings, preserving literal Excel escape sequences.
                    var value = Regex.Replace(Xml(text), "_(?=[xX][0-9a-fA-F]{4}_)", "_x005F_");
                    writer.Write($"""<c r="{(char)('A' + col)}{count}" t="inlineStr" s="{(count == 1 ? 1 : 0)}"><is><t xml:space="preserve">{value}</t></is></c>""");
                }
                writer.Write("</row>");
            }
        }
        writer.Write($"""</sheetData><autoFilter ref="A1:{(char)('A' - 1 + widths.Length)}{count}"/></worksheet>""");
    }
}
