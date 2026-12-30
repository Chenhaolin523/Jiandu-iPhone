import XCTest

/// Runs Apple's automated accessibility audit on the main screens of the installed app.
/// It finds missing descriptions, clipped text, low contrast and small targets. It does not replace testing with VoiceOver.
final class AuditTests: XCTestCase {
    private let app = XCUIApplication(bundleIdentifier: "com.chenhaolin.ReadingBox")

    override func setUp() {
        continueAfterFailure = true
        app.launchArguments = ["-AppleLanguages", "(zh-Hans)", "-AppleLocale", "zh_CN"]
        app.launch()
    }

    private func audit(_ screen: String) throws {
        try app.performAccessibilityAudit { issue in
            let element = issue.element.map { "\($0.elementType.rawValue) \($0.label)" } ?? "no element"
            XCTContext.runActivity(named: "\(screen): \(issue.compactDescription) [\(element)]") { _ in }
            return false
        }
    }

    func testTabs() throws {
        for tab in ["书架", "发现", "设置"] {
            app.tabBars.buttons[tab].tap()
            try audit(tab)
        }
    }

    func testReader() throws {
        app.tabBars.buttons["书架"].tap()
        let book = app.descendants(matching: .any).matching(NSPredicate(format: "label == %@", "岛上来信")).firstMatch
        XCTAssertTrue(book.waitForExistence(timeout: 10))
        book.tap()
        XCTAssertTrue(app.buttons["reader.speech"].waitForExistence(timeout: 10))
        try audit("阅读")
    }

    func testReadingSettings() throws {
        app.tabBars.buttons["设置"].tap()
        app.cells.matching(NSPredicate(format: "label == %@", "阅读与听书")).firstMatch.tap()
        XCTAssertTrue(app.navigationBars["阅读与听书"].waitForExistence(timeout: 5))
        try audit("阅读与听书")
    }
}
