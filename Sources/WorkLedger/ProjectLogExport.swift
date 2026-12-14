import Foundation
import WorkLedgerCore
import zlib

/// The workspace and the local API use the same half-open interval and file writer.
enum ProjectLogExport {
    enum Format: String, CaseIterable {
        case txt, xlsx, docx

        var contentType: String {
            switch self {
            case .txt: return "text/plain; charset=utf-8"
            case .xlsx: return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            case .docx: return "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            }
        }
    }

    static func dayRange(from: String, to: String, calendar: Calendar = .current) throws -> DateInterval {
        // HTML date controls always use Gregorian dates, including on non-Gregorian systems.
        var local = Calendar(identifier: .gregorian)
        local.timeZone = calendar.timeZone
        let format = DateFormatter()
        format.locale = Locale(identifier: "en_US_POSIX")
        format.calendar = local
        format.timeZone = local.timeZone
        format.dateFormat = "yyyy-MM-dd"
        func day(_ value: String) -> Date? {
            guard value.utf8.count == 10, let date = format.date(from: value),
                  format.string(from: date) == value else { return nil }
            return local.startOfDay(for: date)
        }
        guard let first = day(from), let last = day(to), first <= last,
              let nextDay = local.dateInterval(of: .day, for: last)?.end else {
            throw LedgerError.invalid("请选择有效的起止日期。")
        }
        return DateInterval(start: first, end: nextDay)
    }

    static func data(project: Project, range: DateInterval, format: Format, english: Bool) throws -> Data {
        let report = DailyReport(project: project, range: range, english: english)
        for entry in report.entries {
            if let times = entry.stepRecordedAt, times.count != entry.steps.count {
                throw LedgerError.invalid("步骤记录时间必须与步骤一一对应，且日期必须有效。")
            }
        }
        switch format {
        case .txt: return Data(report.text().utf8)
        case .docx: return try report.word()
        case .xlsx: return try report.excel()
        }
    }
}

private struct DailyReport {
    let name: String
    let english: Bool
    let entries: [ProjectLogEntry]
    let period: String
    let participants: [String: String]
    private let clock: DateFormatter

    init(project: Project, range: DateInterval, english: Bool) {
        name = project.name
        self.english = english
        entries = (project.logEntries ?? []).filter {
            $0.endedAt >= range.start && $0.endedAt < range.end
        }.sorted {
            $0.endedAt == $1.endedAt ? $0.id.uuidString < $1.id.uuidString : $0.endedAt < $1.endedAt
        }
        var people = ["self": english ? "Me" : "我"]
        for role in project.members ?? [] { people[role.id.uuidString] = role.name }
        participants = people
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = .current
        formatter.dateFormat = "yyyy-MM-dd"
        let first = formatter.string(from: range.start)
        let last = formatter.string(from: range.end.addingTimeInterval(-0.001))
        period = first == last ? first : "\(first) – \(last)"
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss"
        clock = formatter
    }

    private func time(_ date: Date?) -> String { date.map(clock.string(from:)) ?? "" }
    private func roles(_ entry: ProjectLogEntry) -> String {
        entry.memberIDs.map { participants[$0] ?? $0 }.joined(separator: english ? ", " : "、")
    }
    private var title: String { english ? "Project daily log" : "项目日结记录" }
    private var recorded: String { english ? "Recorded at" : "记录时间" }
    private var empty: String { english ? "No entries in this period." : "所选日期内没有记录。" }

    private enum Line { case title, period, day, author, body, step, link }
    private func lines(_ append: (Line, String) -> Void) {
        append(.title, "\(name) · \(title)")
        append(.period, period)
        if entries.isEmpty { append(.body, empty) }
        var previous = ""
        for entry in entries {
            let end = time(entry.endedAt)
            let date = String(end.prefix(10))
            if previous != date { append(.day, date); previous = date }
            let start = entry.startedAt.map { time($0) + " – " } ?? ""
            append(.author, roles(entry) + "   ·   " + start + end)
            append(.body, entry.body)
            for (i, step) in entry.steps.enumerated() {
                let stamp = time(entry.stepRecordedAt?[i])
                let suffix = stamp.isEmpty ? "" : "   [\(recorded)  \(stamp)]"
                append(.step, "\(i + 1). \(step)\(suffix)")
            }
            for url in entry.links { append(.link, url) }
        }
    }

    func text() -> String {
        var output = ""
        lines { kind, content in
            if kind == .day || kind == .author { output += "\n" }
            output += content + "\n"
        }
        return output
    }

    func word() throws -> Data {
        var content = ""
        var links = ""
        var linkNumber = 0
        lines { kind, text in
            let style: (size: Int, color: String, bold: Bool, before: Int)
            switch kind {
            case .title: style = (36, "142A45", true, 0)
            case .period: style = (21, "556A82", false, 0)
            case .day: style = (28, "1764B5", true, 260)
            case .author: style = (22, "213B59", true, 140)
            case .body: style = (22, "25374B", false, 40)
            case .step: style = (21, "3D536C", false, 0)
            case .link: style = (20, "1263AC", false, 0)
            }
            let multiline = xml(text).replacingOccurrences(of: "\r\n", with: "\n")
                .replacingOccurrences(of: "\r", with: "\n")
                .replacingOccurrences(of: "\n", with: #"</w:t><w:br/><w:t xml:space="preserve">"#)
                .replacingOccurrences(of: "\t", with: #"</w:t><w:tab/><w:t xml:space="preserve">"#)
            let keep = (kind == .author || kind == .day) ? "<w:keepNext/>" : ""
            let indent = (kind == .step || kind == .link) ? #"<w:ind w:left="320"/>"# : ""
            let bold = style.bold ? "<w:b/>" : ""
            var run = """
            <w:r><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:eastAsia="Microsoft YaHei"/>\(bold)<w:color w:val="\(style.color)"/><w:sz w:val="\(style.size)"/></w:rPr><w:t xml:space="preserve">\(multiline)</w:t></w:r>
            """
            if kind == .link && ProjectLogEntry.isValidLink(text) {
                linkNumber += 1
                links += #"<Relationship Id="rId\#(linkNumber)" Type="\#(relNS)/hyperlink" Target="\#(xml(text))" TargetMode="External"/>"#
                run = #"<w:hyperlink r:id="rId\#(linkNumber)">\#(run)</w:hyperlink>"#
            }
            content += """
            <w:p><w:pPr>\(keep)<w:spacing w:before="\(style.before)" w:after="90" w:line="302" w:lineRule="auto"/>\(indent)</w:pPr>\(run)</w:p>
            """
        }
        let document = """
        <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="\(relNS)"><w:body>\(content)<w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1080" w:bottom="1080" w:left="1200" w:right="1200" w:header="500" w:footer="500" w:gutter="0"/></w:sectPr></w:body></w:document>
        """
        return try package(main: "word/document.xml", parts: [
            ("word/document.xml", "wordprocessingml.document.main", document),
            ("word/_rels/document.xml.rels", "", relationships(links))
        ])
    }

    func excel() throws -> Data {
        var log = ReportSheet(widths: [9, 22, 23, 23, 28, 66, 43])
        var steps = ReportSheet(widths: [11, 10, 66, 24])
        try log.add(english ? ["Entry #", "Project", "Start", "End", "Roles", "Entry", "Links"]
                            : ["记录序号", "项目", "开始时间", "结束时间", "项目角色", "日结内容", "相关链接"])
        try steps.add(english ? ["Entry #", "Step #", "Step", recorded] : ["记录序号", "步骤序号", "步骤", recorded])
        for (index, entry) in entries.enumerated() {
            let id = String(index + 1)
            try log.add([id, name, time(entry.startedAt), time(entry.endedAt), roles(entry), entry.body, entry.links.joined(separator: "\n")])
            for (i, step) in entry.steps.enumerated() {
                try steps.add([id, String(i + 1), step, time(entry.stepRecordedAt?[i])])
            }
        }
        let workbook = """
        <workbook xmlns="\(sheetNS)" xmlns:r="\(relNS)"><sheets>
        <sheet name="\(english ? "Entries" : "日结记录")" sheetId="1" r:id="rId1"/>
        <sheet name="\(english ? "Steps" : "步骤")" sheetId="2" r:id="rId2"/>
        </sheets></workbook>
        """
        let refs = relationships("""
        <Relationship Id="rId1" Type="\(relNS)/worksheet" Target="worksheets/sheet1.xml"/>
        <Relationship Id="rId2" Type="\(relNS)/worksheet" Target="worksheets/sheet2.xml"/>
        <Relationship Id="rId3" Type="\(relNS)/styles" Target="styles.xml"/>
        """)
        return try package(main: "xl/workbook.xml", parts: [
            ("xl/workbook.xml", "spreadsheetml.sheet.main", workbook),
            ("xl/_rels/workbook.xml.rels", "", refs),
            ("xl/styles.xml", "spreadsheetml.styles", ReportSheet.styles),
            ("xl/worksheets/sheet1.xml", "spreadsheetml.worksheet", log.sheet),
            ("xl/worksheets/sheet2.xml", "spreadsheetml.worksheet", steps.sheet)
        ])
    }
}

private let relNS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
private let sheetNS = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"

private func xml(_ raw: String) -> String {
    let valid = raw.unicodeScalars.filter {
        $0.value == 9 || $0.value == 10 || $0.value == 13 || ($0.value >= 32 && $0.value != 0xfffe && $0.value != 0xffff)
    }
    return String(valid).replacingOccurrences(of: "&", with: "&amp;")
        .replacingOccurrences(of: "<", with: "&lt;").replacingOccurrences(of: ">", with: "&gt;")
        .replacingOccurrences(of: "\"", with: "&quot;")
}

private struct ReportSheet {
    let widths: [Int]
    private var rows = ""
    private var count = 0

    init(widths: [Int]) { self.widths = widths }

    // Continue oversized cells on another row instead of truncating long notes at Excel's cell limit.
    mutating func add(_ values: [String]) throws {
        var parts = values.map { text -> [String] in
            if text.utf8.count <= 253 || (text.utf8.count <= 32_767 && !text.utf8.contains(10)) { return [text] }
            var chunks = [""], length = 0, breaks = 0
            for scalar in text.unicodeScalars {
                let units = scalar.utf16.count
                if length + units > 32_767 || (scalar == "\n" && breaks >= 253) {
                    chunks.append(""); length = 0; breaks = 0
                }
                if scalar == "\n" { breaks += 1 }
                chunks[chunks.count - 1].unicodeScalars.append(scalar)
                length += units
            }
            return chunks
        }
        let height = parts.map(\.count).max() ?? 1
        parts[0] = Array(repeating: values[0], count: height)
        for line in 0..<height {
            count += 1
            guard count <= 1_048_576 else { throw LedgerError.invalid("记录过多，请缩小导出范围。") }
            var cells = ""
            for (i, pieces) in parts.enumerated() where line < pieces.count {
                let address = "\(UnicodeScalar(65 + i)!)\(count)"
                // Inline strings never execute user content as spreadsheet formulas.
                var value = xml(pieces[line])
                if value.contains("_") {
                    value = value.replacingOccurrences(of: "_(?=[xX][0-9A-Fa-f]{4}_)", with: "_x005F_", options: .regularExpression)
                }
                cells += #"<c r="\#(address)" t="inlineStr" s="\#(count == 1 ? 1 : 0)"><is><t xml:space="preserve">\#(value)</t></is></c>"#
            }
            let h = count == 1 ? #" ht="26" customHeight="1""# : ""
            rows += #"<row r="\#(count)"\#(h)>\#(cells)</row>"#
        }
    }

    var sheet: String {
        let cols = widths.enumerated().map { i, width in
            #"<col min="\#(i+1)" max="\#(i+1)" width="\#(width)" customWidth="1"/>"#
        }.joined()
        return """
        <worksheet xmlns="\(sheetNS)"><sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>
        <cols>\(cols)</cols><sheetData>\(rows)</sheetData><autoFilter ref="A1:\(UnicodeScalar(64 + widths.count)!)\(count)"/></worksheet>
        """
    }

    static let styles = """
    <styleSheet xmlns="\(sheetNS)">
    <fonts count="2"><font><sz val="11"/><color rgb="FF1E344C"/><name val="Calibri"/></font><font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font></fonts>
    <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF215589"/><bgColor indexed="64"/></patternFill></fill></fills>
    <borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
    <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf></cellXfs>
    <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
    </styleSheet>
    """
}

private func relationships(_ xml: String) -> String {
    #"<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">\#(xml)</Relationships>"#
}

private func package(main: String, parts: [(String, String, String)]) throws -> Data {
    let types = parts.filter { !$0.1.isEmpty }.map {
        #"<Override PartName="/\#($0.0)" ContentType="application/vnd.openxmlformats-officedocument.\#($0.1)+xml"/>"#
    }.joined()
    let manifest = """
    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
    <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
    <Default Extension="xml" ContentType="application/xml"/>\(types)</Types>
    """
    let root = relationships(#"<Relationship Id="rId1" Type="\#(relNS)/officeDocument" Target="\#(main)"/>"#)
    let files = [("[Content_Types].xml", manifest), ("_rels/.rels", root)] + parts.map { ($0.0, $0.2) }
    return try OfficeArchive.zip(files)
}

/// A small, in-memory ZIP writer for the fixed set of UTF-8 XML parts. No shell, temp files or user-supplied paths.
private enum OfficeArchive {
    static func zip(_ files: [(String, String)]) throws -> Data {
        var archive = Data(), directory = Data()
        let tooLarge = LedgerError.invalid("记录过多，请缩小导出范围。")
        for (path, xml) in files {
            let bytes = Data(xml.utf8), filename = Data(path.utf8)
            guard bytes.count < Int(UInt32.max), archive.count < Int(UInt32.max) else { throw tooLarge }
            let crc = bytes.withUnsafeBytes { crc32(0, $0.bindMemory(to: Bytef.self).baseAddress, uInt(bytes.count)) }
            // Apple's ZLIB compression algorithm emits raw RFC 1951 deflate streams as required by ZIP.
            let stream = try (bytes as NSData).compressed(using: .zlib) as Data
            let compressed = stream.count < bytes.count
            let payload = compressed ? stream : bytes
            var common = Data()
            common.u16(20); common.u16(0); common.u16(compressed ? 8 : 0)
            common.u16(0); common.u16(33) // DOS epoch, 1980-01-01
            common.u32(Int(crc)); common.u32(payload.count); common.u32(bytes.count)
            common.u16(filename.count); common.u16(0)
            directory.u32(0x02014b50); directory.u16(20); directory.append(common)
            directory.u16(0); directory.u16(0); directory.u16(0); directory.u32(0); directory.u32(archive.count)
            directory.append(filename)
            archive.u32(0x04034b50); archive.append(common); archive.append(filename); archive.append(payload)
        }
        guard archive.count + directory.count < Int(UInt32.max) else { throw tooLarge }
        let start = archive.count
        archive.append(directory)
        archive.u32(0x06054b50); archive.u16(0); archive.u16(0)
        archive.u16(files.count); archive.u16(files.count); archive.u32(directory.count); archive.u32(start); archive.u16(0)
        return archive
    }
}

private extension Data {
    mutating func u16(_ n: Int) {
        var value = UInt16(n).littleEndian
        Swift.withUnsafeBytes(of: &value) { append(contentsOf: $0) }
    }
    mutating func u32(_ n: Int) {
        var value = UInt32(n).littleEndian
        Swift.withUnsafeBytes(of: &value) { append(contentsOf: $0) }
    }
}
