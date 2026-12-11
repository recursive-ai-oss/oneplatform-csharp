
// Drives the system pickers and notification prompts of the probe's `--shell <mode>` runs (see ShellSelfTest.cs): the document picker is a
// remote view that lives inside the app's own accessibility hierarchy, and the permission prompt and banners belong to SpringBoard. The
// results are read afterwards from the app's Documents/oneplatform-stdout.txt by ios/shell-check.sh. Files sit in the probe's Documents
// folder, which Files lists under "On My iPhone" (the probe's Info.plist turns file sharing on).
final class ShellProofTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    private func launch(_ mode: String, id: String = "probe-1") -> XCUIApplication {
        let app = XCUIApplication(bundleIdentifier: "dev.oneplatform.probe")
        app.launchArguments = ["--shell", mode, id]
        app.launch()
        return app
    }

    private func element(_ app: XCUIApplication, _ label: String) -> XCUIElement {
        app.descendants(matching: .any).matching(NSPredicate(format: "label == %@ OR identifier == %@", label, label)).firstMatch
    }

    private func tap(_ app: XCUIApplication, _ label: String, timeout: TimeInterval = 20) {
        let e = element(app, label)
        if !e.waitForExistence(timeout: timeout) {
            print("shell: no element labelled \(label); tree:\n\(app.debugDescription)")
            XCTFail("no element labelled \(label)")
            return
        }
        e.tap()
        print("shell: tapped \(label)")
    }

    // Opens the folder of the probe's documents in the picker's browse view.
    private func browse(_ app: XCUIApplication) {
        if element(app, "On My iPhone").waitForExistence(timeout: 20) { tap(app, "On My iPhone") }
        if element(app, "OnePlatform probe").waitForExistence(timeout: 10) { tap(app, "OnePlatform probe") }
    }

    private func shot(_ name: String) {
        let a = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        a.name = name
        a.lifetime = .keepAlways
        add(a)
        try? XCUIScreen.main.screenshot().pngRepresentation.write(to: URL(fileURLWithPath: "/tmp/oneplatform-shell-\(name).png"))
    }

    func testOpenOne() {
        let app = launch("open")
        browse(app)
        shot("open-picker")
        tap(app, "a.txt")
        Thread.sleep(forTimeInterval: 4)
    }

    func testOpenMany() {
        let app = launch("openmany")
        browse(app)
        tap(app, "Select")
        tap(app, "a.txt")
        tap(app, "b.txt")
        shot("openmany-selected")
        tap(app, "Open")
        Thread.sleep(forTimeInterval: 4)
    }

    func testOpenCancel() {
        let app = launch("open")
        browse(app)
        tap(app, "Cancel")
        Thread.sleep(forTimeInterval: 4)
    }

    func testSave() {
        let app = launch("save")
        browse(app)
        shot("save-picker")
        if element(app, "Save").waitForExistence(timeout: 10) { tap(app, "Save") } else { tap(app, "Done") }
        Thread.sleep(forTimeInterval: 4)
    }

    func testFolder() {
        let app = launch("folder")
        browse(app)
        shot("folder-picker")
        tap(app, "pickme")
        tap(app, "Open")
        Thread.sleep(forTimeInterval: 4)
    }

    func testPhotos() {
        let app = launch("openimage")
        shot("photos-picker")
        let first = app.images.firstMatch
        XCTAssertTrue(first.waitForExistence(timeout: 20), "the photo picker shows no pictures")
        first.tap()
        tap(app, "Add")
        Thread.sleep(forTimeInterval: 5)
    }

    private var springboard: XCUIApplication { XCUIApplication(bundleIdentifier: "com.apple.springboard") }

    func testNotifyDenied() {
        let app = launch("notify")
        let alertButton = springboard.alerts.buttons.matching(NSPredicate(format: "label CONTAINS[c] 'allow' AND label CONTAINS[c] 'n'")).firstMatch
        shot("notify-prompt-wait")
        let dont = springboard.alerts.buttons.matching(NSPredicate(format: "label BEGINSWITH[c] 'Don'")).firstMatch
        XCTAssertTrue(dont.waitForExistence(timeout: 20), "no permission prompt; \(alertButton)")
        shot("notify-prompt")
        dont.tap()
        Thread.sleep(forTimeInterval: 4)
        _ = app
    }

    func testNotifyAllowed() {
        let app = launch("notify")
        let allow = springboard.alerts.buttons["Allow"]
        if allow.waitForExistence(timeout: 20) { allow.tap() }
        Thread.sleep(forTimeInterval: 3)
        shot("notify-banner")
        // The notification shows as a banner even while the app is in front; tapping it is the default action.
        let banner = springboard.otherElements["Notification"].firstMatch
        if banner.waitForExistence(timeout: 10) {
            banner.tap()
        } else {
            print("shell: no banner; tree:\n\(springboard.debugDescription)")
            XCTFail("no banner")
        }
        Thread.sleep(forTimeInterval: 4)
        _ = app
    }
}
