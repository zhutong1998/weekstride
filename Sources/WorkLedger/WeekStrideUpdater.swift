import AppKit
import Combine
import CoreServices
import CryptoKit
import Foundation

struct WeekStrideVersion: Comparable {
    let release: [Int]
    let build: Int

    init?(_ name: String, build: String) {
        let components = name.split(separator: ".", omittingEmptySubsequences: false)
        guard components.count == 3, components.allSatisfy(Self.isVersionNumber),
              Self.isVersionNumber(Substring(build)), let number = Int(build) else { return nil }
        release = components.compactMap { Int($0) }
        self.build = number
    }

    static func < (lhs: Self, rhs: Self) -> Bool {
        lhs.release == rhs.release ? lhs.build < rhs.build : lhs.release.lexicographicallyPrecedes(rhs.release)
    }

    private static func isVersionNumber(_ input: Substring) -> Bool {
        !input.isEmpty && input.count <= 9 && (input.count == 1 || input.first != "0")
            && input.utf8.allSatisfy { (48...57).contains($0) }
    }
}

struct WeekStrideRelease: Sendable {
    static let page = URL(string: "https://github.com/zhutong1998/weekstride/releases/latest")!
    static let api = URL(string: "https://api.github.com/repos/zhutong1998/weekstride/releases/latest")!
    static let maximumArchiveSize = 100_000_000

    let label: String
    let notesURL: URL
    let downloadURL: URL
    let size: Int
    let sha256: String

    var filename: String { downloadURL.lastPathComponent }

    static func available(in data: Data, newerThan installed: WeekStrideVersion) throws -> Self? {
        let release = try JSONDecoder().decode(ReleaseResponse.self, from: data)
        guard !release.draft, !release.prerelease, release.tagName.hasPrefix("v"),
              let marketingVersion = WeekStrideVersion(String(release.tagName.dropFirst()), build: "0") else {
            throw UpdateError.invalidRelease
        }
        if marketingVersion.release.lexicographicallyPrecedes(installed.release) { return nil }

        let displayVersion = String(release.tagName.dropFirst())
        let prefix = "weekstride-\(displayVersion)-"
        let suffix = "-macos-arm64.zip"
        let declared = release.assets.compactMap { asset -> (Asset, WeekStrideVersion)? in
            guard asset.name.hasPrefix(prefix), asset.name.hasSuffix(suffix), asset.name.count > prefix.count + suffix.count,
                  let version = WeekStrideVersion(displayVersion, build: String(asset.name.dropFirst(prefix.count).dropLast(suffix.count))) else { return nil }
            return (asset, version)
        }
        guard let (asset, candidate) = declared.max(by: { $0.1 < $1.1 }) else { throw UpdateError.invalidRelease }
        guard candidate > installed else { return nil }

        let base = "https://github.com/zhutong1998/weekstride/releases"
        guard let downloadURL = URL(string: "\(base)/download/\(release.tagName)/\(asset.name)"),
              asset.browserDownloadURL == downloadURL, (1...maximumArchiveSize).contains(asset.size),
              let notesURL = URL(string: "\(base)/tag/\(release.tagName)") else { throw UpdateError.invalidRelease }
        guard let digest = asset.digest, digest.hasPrefix("sha256:") else { throw UpdateError.missingChecksum }
        let sha256 = digest.dropFirst("sha256:".count).lowercased()
        guard sha256.count == 64, sha256.utf8.allSatisfy({ (48...57).contains($0) || (97...102).contains($0) }) else {
            throw UpdateError.missingChecksum
        }
        return Self(label: "\(displayVersion) (\(candidate.build))", notesURL: notesURL,
                    downloadURL: downloadURL, size: asset.size, sha256: sha256)
    }

    func verifyArchive(at url: URL) throws {
        let properties = try url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard properties.isRegularFile == true, properties.isSymbolicLink != true, properties.fileSize == size else {
            throw UpdateError.corruptArchive
        }
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        var hash = SHA256()
        var remaining = size
        while remaining > 0 {
            guard let block = try file.read(upToCount: min(remaining, 1 << 20)), !block.isEmpty else { throw UpdateError.corruptArchive }
            remaining -= block.count
            hash.update(data: block)
        }
        guard try file.read(upToCount: 1)?.isEmpty != false,
              hash.finalize().map({ String(format: "%02x", $0) }).joined() == sha256 else { throw UpdateError.corruptArchive }
    }

    private struct ReleaseResponse: Decodable {
        let tagName: String
        let draft: Bool
        let prerelease: Bool
        let assets: [Asset]
        enum CodingKeys: String, CodingKey {
            case tagName = "tag_name"
            case draft, prerelease, assets
        }
    }

    private struct Asset: Decodable {
        let name: String
        let size: Int
        let digest: String?
        let browserDownloadURL: URL
        enum CodingKeys: String, CodingKey {
            case browserDownloadURL = "browser_download_url"
            case name, size, digest
        }
    }
}

enum UpdateError: LocalizedError {
    case invalidRelease, missingChecksum, corruptArchive, network, noCache
    var errorDescription: String? {
        switch self {
        case .invalidRelease: return L("GitHub 未提供适用于此版本的正式更新包。")
        case .missingChecksum: return L("发布包缺少有效的 SHA-256 校验值，请查看 GitHub 发布页。")
        case .corruptArchive: return L("更新包校验失败，请重新下载。")
        case .network: return L("无法连接 GitHub 获取更新，请稍后重试。")
        case .noCache: return L("无法保存更新包，请检查当前账户权限。")
        }
    }
}

private actor UpdateArchiveStore {
    let directory: URL

    init(directory: URL) { self.directory = directory }

    func existingArchive(for release: WeekStrideRelease) -> URL? {
        let archive = directory.appendingPathComponent(release.filename)
        guard (try? release.verifyArchive(at: archive)) != nil,
              let properties = try? archive.resourceValues(forKeys: [.quarantinePropertiesKey]),
              properties.quarantineProperties != nil else { return nil }
        return archive
    }

    func store(_ download: URL, release: WeekStrideRelease) throws -> URL {
        try Task.checkCancellation()
        guard try download.resourceValues(forKeys: [.fileSizeKey]).fileSize == release.size else { throw UpdateError.corruptArchive }
        let files = FileManager.default
        try files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])

        let destination = directory.appendingPathComponent(release.filename)
        let incoming = directory.appendingPathComponent(".incoming-\(UUID())")
        defer { try? files.removeItem(at: incoming) }
        try files.copyItem(at: download, to: incoming)
        try release.verifyArchive(at: incoming)
        try markDownloaded(incoming, release: release)
        try Task.checkCancellation()
        if files.fileExists(atPath: destination.path) {
            _ = try files.replaceItemAt(destination, withItemAt: incoming, options: [.usingNewMetadataOnly])
        } else {
            try files.moveItem(at: incoming, to: destination)
        }
        return destination
    }

    private func markDownloaded(_ file: URL, release: WeekStrideRelease) throws {
        var url = file
        var properties = URLResourceValues()
        properties.quarantineProperties = [
            kLSQuarantineAgentNameKey as String: "WeekStride",
            kLSQuarantineTypeKey as String: kLSQuarantineTypeWebDownload as String,
            kLSQuarantineOriginURLKey as String: release.notesURL,
            kLSQuarantineDataURLKey as String: release.downloadURL
        ]
        try url.setResourceValues(properties)
        guard try url.resourceValues(forKeys: [.quarantinePropertiesKey]).quarantineProperties != nil else { throw UpdateError.noCache }
    }
}

@MainActor
final class WeekStrideUpdater: ObservableObject {
    private static let automaticKey = "downloadUpdatesAutomatically"
    private static let lastCheckKey = "lastUpdateCheck"
    private static let interval: TimeInterval = 24 * 60 * 60
    private let defaults: UserDefaults
    private let installed: WeekStrideVersion?
    private let archives: UpdateArchiveStore?
    private let session: URLSession
    private var work: Task<Void, Never>?
    private var automaticWork = false

    @Published private(set) var automatic: Bool
    @Published private(set) var available: WeekStrideRelease?
    @Published private(set) var archiveURL: URL?
    @Published private(set) var busy = false
    @Published private var statusMessage: String.LocalizationValue = ""
    @Published private var error: String?
    var status: String { error ?? L(statusMessage) }
    var isAvailable: Bool { installed != nil }

    init(bundle: Bundle = .main, defaults: UserDefaults = .standard) {
        self.defaults = defaults
        automatic = defaults.bool(forKey: Self.automaticKey)
        let bundleID = bundle.bundleIdentifier ?? "local.workledger.dev"
        #if arch(arm64)
        if (bundleID == "local.workledger" || bundleID.hasPrefix("local.workledger.qa.")), bundle.bundleURL.pathExtension == "app",
           ProcessInfo.processInfo.environment["WORKLEDGER_DATA_DIR"] == nil,
           let name = bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String,
           let build = bundle.object(forInfoDictionaryKey: "CFBundleVersion") as? String {
            installed = WeekStrideVersion(name, build: build)
        } else { installed = nil }
        #else
        installed = nil
        #endif
        archives = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first.map {
            UpdateArchiveStore(directory: $0.appendingPathComponent(bundleID, isDirectory: true)
                .appendingPathComponent("Updates", isDirectory: true))
        }
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = 20
        configuration.timeoutIntervalForResource = 120
        configuration.urlCache = nil
        configuration.httpCookieStorage = nil
        configuration.urlCredentialStorage = nil
        session = URLSession(configuration: configuration)
    }

    func setAutomatic(_ value: Bool) {
        guard isAvailable, automatic != value else { return }
        automatic = value
        defaults.set(value, forKey: Self.automaticKey)
        if value {
            if !busy { check(automaticRequest: true) }
        } else if automaticWork {
            work?.cancel()
        }
    }

    func checkAutomaticallyIfNeeded(now: Date = Date()) {
        let last = defaults.object(forKey: Self.lastCheckKey) as? Date
        guard !busy, isAvailable, Self.shouldCheckAutomatically(optedIn: automatic, last: last, now: now) else { return }
        check(automaticRequest: true)
    }

    static func shouldCheckAutomatically(optedIn: Bool, last: Date?, now: Date) -> Bool {
        guard optedIn else { return false }
        guard let elapsed = last.map(now.timeIntervalSince) else { return true }
        return elapsed < 0 || elapsed >= interval
    }

    func check(automaticRequest: Bool = false) {
        guard !busy, let installed else { return }
        begin(automaticRequest: automaticRequest, message: "正在检查更新…") { [self] in
            defaults.set(Date(), forKey: Self.lastCheckKey)
            var request = URLRequest(url: WeekStrideRelease.api)
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            request.setValue("WeekStride", forHTTPHeaderField: "User-Agent")
            let (data, response) = try await session.data(for: request)
            guard let http = response as? HTTPURLResponse, http.statusCode == 200, http.url == WeekStrideRelease.api,
                  data.count < 2_000_000 else { throw UpdateError.network }
            try Task.checkCancellation()
            available = try WeekStrideRelease.available(in: data, newerThan: installed)
            archiveURL = nil
            if let release = available {
                statusMessage = "发现新版本 \(release.label)。"
                if automatic { try await prepare(release) }
                else if let url = await archives?.existingArchive(for: release) { showStaged(url, release: release) }
            } else {
                statusMessage = "已是最新版本。"
            }
        }
    }

    func download() {
        guard !busy, let available else { return }
        begin(automaticRequest: false, message: "正在下载并校验更新包…") { [self] in
            try await prepare(available)
        }
    }

    func revealArchive() {
        guard let url = archiveURL, !busy, let available else { return }
        begin(automaticRequest: false, message: "正在校验更新包…") { [self] in
            guard await archives?.existingArchive(for: available) == url else {
                archiveURL = nil
                throw UpdateError.corruptArchive
            }
            showStaged(url, release: available)
            NSWorkspace.shared.activateFileViewerSelecting([url])
        }
    }

    private func prepare(_ release: WeekStrideRelease) async throws {
        guard let archives else { throw UpdateError.noCache }
        statusMessage = "正在下载并校验更新包…"
        if let url = await archives.existingArchive(for: release) {
            showStaged(url, release: release)
            return
        }
        let (temporary, response) = try await session.download(from: release.downloadURL)
        defer { try? FileManager.default.removeItem(at: temporary) }
        let allowedHosts = ["github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"]
        guard let http = response as? HTTPURLResponse, http.statusCode == 200, http.url?.scheme == "https",
              http.url?.host.map(allowedHosts.contains) == true else { throw UpdateError.network }
        try Task.checkCancellation()
        showStaged(try await archives.store(temporary, release: release), release: release)
    }

    private func showStaged(_ url: URL, release: WeekStrideRelease) {
        archiveURL = url
        statusMessage = "已下载并校验 \(release.label)。"
    }

    private func begin(automaticRequest: Bool, message: String.LocalizationValue,
                       operation: @escaping @MainActor () async throws -> Void) {
        busy = true
        error = nil
        statusMessage = message
        automaticWork = automaticRequest
        work = Task {
            defer { busy = false; automaticWork = false; work = nil }
            do { try await operation() }
            catch {
                if Task.isCancelled { statusMessage = "" }
                else { self.error = (error as? UpdateError)?.localizedDescription ?? L("检查或下载更新失败，请稍后重试。") }
            }
        }
    }
}
