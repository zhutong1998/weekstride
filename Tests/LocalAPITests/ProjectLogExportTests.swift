import Foundation
import WorkLedgerCore
import XCTest
@testable import WorkLedger

final class ProjectLogExportTests: XCTestCase {
    func testDayRangeValidatesGregorianDatesAndUsesLocalMidnights() throws {
        var calendar = Calendar(identifier: .gregorian)
        calendar.timeZone = try XCTUnwrap(TimeZone(identifier: "America/Los_Angeles"))
        for (day, hours) in [("2026-03-08", 23), ("2026-11-01", 25)] {
            let range = try ProjectLogExport.dayRange(from: day, to: day, calendar: calendar)
            XCTAssertEqual(range.duration, TimeInterval(hours * 3600))
            XCTAssertEqual(calendar.component(.hour, from: range.end), 0)
        }
        for bad in ["2026-02-29", "2026-12-32", "2026-2-1", "2026-12-14T00:00:00"] {
            XCTAssertThrowsError(try ProjectLogExport.dayRange(from: bad, to: bad))
        }
        XCTAssertThrowsError(try ProjectLogExport.dayRange(from: "2026-12-14", to: "2026-12-13"))
    }

    func testOfficeExportsContainSharedEntriesStepsAndOptionalTimes() throws {
        let range = try ProjectLogExport.dayRange(from: "2026-12-14", to: "2026-12-14")
        let member = ProjectMember(name: "小曹 & Co.")
        let first = ProjectLogEntry(memberIDs: ["self", member.id.uuidString], body: "=A1&<示例>\n第二行",
            steps: ["=1+1", "核对内容"], stepRecordedAt: [nil, range.start.addingTimeInterval(3735)],
            links: ["https://example.org/?a=1&b=2"], startedAt: range.start.addingTimeInterval(-60), endedAt: range.start)
        let last = ProjectLogEntry(body: "最后一条", endedAt: range.end.addingTimeInterval(-1))
        let outside = ProjectLogEntry(body: "不应出现", endedAt: range.end)
        let project = Project(name: "项目", members: [member], logEntries: [last, outside, first])
        func export(_ format: ProjectLogExport.Format) throws -> Data {
            try ProjectLogExport.data(project: project, range: range, format: format, english: false)
        }
        let text = String(decoding: try export(.txt), as: UTF8.self)
        XCTAssertTrue(text.contains("我、小曹 & Co."))
        XCTAssertTrue(text.contains("1. =1+1\n2. 核对内容"))
        XCTAssertEqual(text.components(separatedBy: "记录时间").count, 2)
        XCTAssertFalse(text.contains("不应出现"))
        let word = try export(.docx)
        let document = try xml(in: word, at: "word/document.xml")
        let relations = try xml(in: word, at: "word/_rels/document.xml.rels")
        XCTAssertTrue(relations.contains("https://example.org/?a=1&amp;b=2"))
        XCTAssertTrue(document.contains("=A1&amp;&lt;示例&gt;"))
        XCTAssertTrue(document.contains("记录时间  2026-12-14 01:02:15"))
        XCTAssertFalse(document.contains("不应出现"))
        let excel = try export(.xlsx)
        let entries = try xml(in: excel, at: "xl/worksheets/sheet1.xml")
        let steps = try xml(in: excel, at: "xl/worksheets/sheet2.xml")
        XCTAssertTrue(entries.contains("我、小曹 &amp; Co."))
        XCTAssertTrue(entries.contains("=A1&amp;&lt;示例&gt;\n第二行"))
        XCTAssertLessThan(try XCTUnwrap(entries.range(of: "示例")).lowerBound, try XCTUnwrap(entries.range(of: "最后一条")).lowerBound)
        XCTAssertFalse(entries.contains("不应出现"))
        XCTAssertTrue(steps.contains("=1+1"))
        XCTAssertFalse(steps.contains("<f>"))
        XCTAssertEqual(steps.components(separatedBy: "2026-12-14 01:02:15").count, 2)
    }

    func testExcelContinuesLongEntriesAcrossRows() throws {
        let range = try ProjectLogExport.dayRange(from: "2026-12-14", to: "2026-12-14")
        let note = String(repeating: "a", count: 32_766) + "🗓尾"
        let project = Project(name: "Test", logEntries: [ProjectLogEntry(body: note, endedAt: range.start)])
        let data = try ProjectLogExport.data(project: project, range: range, format: .xlsx, english: true)
        let sheet = try xml(in: data, at: "xl/worksheets/sheet1.xml")
        XCTAssertTrue(sheet.contains(#"r="F3""#))
        XCTAssertTrue(sheet.contains("🗓尾"))
    }

    private func xml(in archive: Data, at path: String) throws -> String {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + ".zip")
        try archive.write(to: file)
        defer { try? FileManager.default.removeItem(at: file) }
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/unzip")
        unzip.arguments = ["-p", file.path, path]
        let output = Pipe()
        unzip.standardOutput = output
        try unzip.run()
        let data = output.fileHandleForReading.readDataToEndOfFile()
        unzip.waitUntilExit()
        XCTAssertEqual(unzip.terminationStatus, 0)
        XCTAssertTrue(XMLParser(data: data).parse(), path)
        return String(decoding: data, as: UTF8.self)
    }
}
