import Foundation
import XCTest
@testable import WorkLedger

final class WeekStrideUpdaterTests: XCTestCase {
    private let digest = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"

    func testSameVersionOnlyOffersAHigherBuildAndNeverOffersDowngrades() throws {
        let installed = try XCTUnwrap(WeekStrideVersion("0.8.8", build: "74"))
        XCTAssertNil(try WeekStrideRelease.available(in: release(version: "0.8.7", build: "100"), newerThan: installed))
        XCTAssertNil(try WeekStrideRelease.available(in: release(build: "73"), newerThan: installed))
        XCTAssertNil(try WeekStrideRelease.available(in: release(build: "74"), newerThan: installed))
        XCTAssertEqual(try WeekStrideRelease.available(in: release(build: "75"), newerThan: installed)?.label, "0.8.8 (75)")
        XCTAssertEqual(try WeekStrideRelease.available(in: release(version: "0.8.10", build: "76"), newerThan: installed)?.label, "0.8.10 (76)")
    }

    func testRequiresOfficialDownloadAndSHA256Digest() throws {
        let installed = try XCTUnwrap(WeekStrideVersion("0.8.8", build: "74"))
        XCTAssertThrowsError(try WeekStrideRelease.available(
            in: release(url: "https://example.org/weekstride-0.8.8-75-macos-arm64.zip"), newerThan: installed
        )) { XCTAssertEqual($0 as? UpdateError, .invalidRelease) }
        XCTAssertThrowsError(try WeekStrideRelease.available(in: release(checksum: ""), newerThan: installed)) {
            XCTAssertEqual($0 as? UpdateError, .missingChecksum)
        }
        XCTAssertThrowsError(try WeekStrideRelease.available(in: release(prerelease: true), newerThan: installed)) {
            XCTAssertEqual($0 as? UpdateError, .invalidRelease)
        }
    }

    func testVerificationRejectsModifiedSameSizeArchive() throws {
        let installed = try XCTUnwrap(WeekStrideVersion("0.8.8", build: "74"))
        let update = try XCTUnwrap(WeekStrideRelease.available(in: release(), newerThan: installed))
        let archive = FileManager.default.temporaryDirectory.appendingPathComponent("WeekStrideUpdaterTest-\(UUID())")
        defer { try? FileManager.default.removeItem(at: archive) }

        try Data("abc".utf8).write(to: archive)
        XCTAssertNoThrow(try update.verifyArchive(at: archive))
        try Data("acb".utf8).write(to: archive)
        XCTAssertThrowsError(try update.verifyArchive(at: archive)) {
            XCTAssertEqual($0 as? UpdateError, .corruptArchive)
        }
    }

    @MainActor
    func testBackgroundCheckRequiresOptInAndObservesDailyInterval() {
        let now = Date(timeIntervalSince1970: 200_000)
        XCTAssertFalse(WeekStrideUpdater.shouldCheckAutomatically(optedIn: false, last: nil, now: now))
        XCTAssertTrue(WeekStrideUpdater.shouldCheckAutomatically(optedIn: true, last: nil, now: now))
        XCTAssertFalse(WeekStrideUpdater.shouldCheckAutomatically(optedIn: true, last: now.addingTimeInterval(-86_399), now: now))
        XCTAssertTrue(WeekStrideUpdater.shouldCheckAutomatically(optedIn: true, last: now.addingTimeInterval(-86_400), now: now))
        XCTAssertTrue(WeekStrideUpdater.shouldCheckAutomatically(optedIn: true, last: now.addingTimeInterval(300), now: now))
    }

    private func release(version: String = "0.8.8", build: String = "75", url: String? = nil,
                         checksum: String? = nil, prerelease: Bool = false) throws -> Data {
        let filename = "weekstride-\(version)-\(build)-macos-arm64.zip"
        return try JSONSerialization.data(withJSONObject: [
            "tag_name": "v\(version)", "draft": false, "prerelease": prerelease,
            "assets": [[
                "name": filename, "size": 3, "digest": checksum ?? digest,
                "browser_download_url": url ?? "https://github.com/zhutong1998/weekstride/releases/download/v\(version)/\(filename)"
            ]]
        ])
    }
}
