import XCTest

// Reads the probe app the way an assistive technology does: elements are found by label and role through the accessibility tree the
// app exposes (UIAccessibility), values are read, controls are tapped through their elements, and text is typed into the field. The
// element tree is printed to the test output. Run it with the probe app installed (bundle id dev.oneplatform.probe).
final class AxProofTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    func testProbeTree() throws {
        let app = XCUIApplication(bundleIdentifier: "dev.oneplatform.probe")
        app.launch()

        // The controls are buttons with their labels; the status line is static text.
        let email = app.buttons["EMAIL"]
        XCTAssertTrue(email.waitForExistence(timeout: 20), "no button labelled EMAIL")
        for label in ["TEXT", "EMAIL", "NUMBER", "PASSWORD", "HIDE", "COPY", "PASTE", "URL", "SHARE"] {
            XCTAssertTrue(app.buttons[label].exists, "no button labelled \(label)")
        }
        let status = app.staticTexts.matching(NSPredicate(format: "label BEGINSWITH 'FRAMES'")).firstMatch
        XCTAssertTrue(status.exists, "no status text")
        print("ax: status label = \(status.label)")
        print("ax: EMAIL frame = \(email.frame), hittable = \(email.isHittable), enabled = \(email.isEnabled)")
        print("ax: tree before:\n\(app.debugDescription)")

        // Tap through the element: the app opens the email keyboard.
        email.tap()
        XCTAssertTrue(app.keyboards.firstMatch.waitForExistence(timeout: 10), "tapping EMAIL did not bring up the keyboard")
        print("ax: keyboard is up after tapping EMAIL")

        // The field: an element labelled Field. Its text is its value; typeText needs it to have keyboard focus.
        let field = app.descendants(matching: .any).matching(NSPredicate(format: "label == 'Field'")).firstMatch
        XCTAssertTrue(field.exists, "no element labelled Field")
        print("ax: field type = \(field.elementType.rawValue), value = \(String(describing: field.value))")
        field.tap()
        field.typeText("hello")
        let deadline = Date().addingTimeInterval(8)
        var read = ""
        while Date() < deadline {
            read = (app.descendants(matching: .any).matching(NSPredicate(format: "label == 'Field'")).firstMatch.value as? String) ?? ""
            if read.contains("hello") { break }
            Thread.sleep(forTimeInterval: 0.3)
        }
        print("ax: field value after typeText = \(read)")
        XCTAssertTrue(read.contains("hello"), "the field does not read back what was typed")
        print("ax: tree after:\n\(app.debugDescription)")
    }
}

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

    // A file or folder in the picker's list: a cell whose label starts with the name, the extension's dot written as ", " (VoiceOver style).
    private func tapItem(_ app: XCUIApplication, _ name: String) {
        let spoken = name.replacingOccurrences(of: ".", with: ", ")
        let cell = app.cells.matching(NSPredicate(format: "label BEGINSWITH %@ OR identifier BEGINSWITH %@", spoken, spoken)).firstMatch
        if !cell.waitForExistence(timeout: 20) {
            print("shell: no item named \(name); tree:\n\(app.debugDescription)")
            XCTFail("no item named \(name)")
            return
        }
        cell.tap()
        print("shell: tapped item \(name)")
    }

    // Opens the folder of the probe's documents in the picker's browse view.
    private func browse(_ app: XCUIApplication) {
        // The picker opens on Recents; Browse lists the locations.
        if element(app, "Browse").waitForExistence(timeout: 20) { tap(app, "Browse") }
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
        tapItem(app, "a.txt")
        Thread.sleep(forTimeInterval: 4)
    }

    // Picks a file with a lasting grant; the probe saves the bookmark it is given, and later runs reopen it without any picker.
    func testPersist() {
        let app = launch("persist")
        browse(app)
        tapItem(app, "c.txt")
        Thread.sleep(forTimeInterval: 4)
    }

    func testOpenMany() {
        let app = launch("openmany")
        browse(app)
        // A picker that allows several starts in selection mode: tapping an item selects it.
        tapItem(app, "a.txt")
        tapItem(app, "b.txt")
        shot("openmany-selected")
        tap(app, "Open")
        Thread.sleep(forTimeInterval: 4)
    }

    func testOpenCancel() {
        let app = launch("open")
        browse(app)
        // The sheet is dismissed the way a person does it too: by dragging it down from its top edge, which has no delegate call of the
        // picker's own, so the app hears of it through the presentation controller.
        Thread.sleep(forTimeInterval: 2)
        let from = app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 70.0 / 874.0))
        let to = app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.98))
        from.press(forDuration: 0.2, thenDragTo: to)
        print("shell: dragged the sheet down")
        Thread.sleep(forTimeInterval: 3)
        shot("cancel-after")
        Thread.sleep(forTimeInterval: 2)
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
        tapItem(app, "pickme")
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

// The form pickers (SystemPickers, ColorChooser): launches the probe with `--shell <mode>`, drives the sheet the way a person does and leaves
// the probe's answer in its console log for picker-check.sh to read.
final class PickerProofTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    private func launch(_ mode: String) -> XCUIApplication {
        let app = XCUIApplication(bundleIdentifier: "dev.oneplatform.probe")
        app.launchArguments = ["--shell", mode, "probe-1"]
        app.launch()
        return app
    }

    private func element(_ app: XCUIApplication, _ label: String) -> XCUIElement {
        app.descendants(matching: .any).matching(NSPredicate(format: "label == %@ OR identifier == %@", label, label)).firstMatch
    }

    private func tap(_ app: XCUIApplication, _ label: String, timeout: TimeInterval = 20) {
        let e = element(app, label)
        if !e.waitForExistence(timeout: timeout) {
            print("picker: no element labelled \(label); tree:\n\(app.debugDescription)")
            XCTFail("no element labelled \(label)")
            return
        }
        e.tap()
        print("picker: tapped \(label)")
    }

    // A calendar day or a list row whose label contains the text.
    private func tapContaining(_ app: XCUIApplication, _ text: String, timeout: TimeInterval = 20) {
        let e = app.descendants(matching: .any).matching(NSPredicate(format: "label CONTAINS %@", text)).firstMatch
        if !e.waitForExistence(timeout: timeout) {
            print("picker: nothing contains \(text); tree:\n\(app.debugDescription)")
            XCTFail("nothing contains \(text)")
            return
        }
        e.tap()
        print("picker: tapped \(text)")
    }

    private func shot(_ name: String) {
        let a = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        a.name = name
        a.lifetime = .keepAlways
        add(a)
        try? XCUIScreen.main.screenshot().pngRepresentation.write(to: URL(fileURLWithPath: "/tmp/oneplatform-picker-\(name).png"))
    }

    private func swipeDown(_ app: XCUIApplication) {
        let from = app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.12))
        let to = app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.98))
        from.press(forDuration: 0.2, thenDragTo: to)
    }

    func testDate() {
        let app = launch("date")
        tap(app, "Done", timeout: 30)  // waits for the sheet; the calendar is shown on the start month
        Thread.sleep(forTimeInterval: 3)
    }

    func testDateChoose() {
        let app = launch("date")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        shot("date-open")
        tapContaining(app, "March 20")
        Thread.sleep(forTimeInterval: 1)
        shot("date-chosen")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testDateCancel() {
        let app = launch("date")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        Thread.sleep(forTimeInterval: 2)  // the sheet is still sliding in right after it appears
        tap(app, "Cancel")
        Thread.sleep(forTimeInterval: 3)
    }

    func testDateSwipe() {
        let app = launch("date")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        Thread.sleep(forTimeInterval: 2)
        swipeDown(app)
        Thread.sleep(forTimeInterval: 3)
        shot("date-swiped")
    }

    func testTime() {
        let app = launch("time")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        shot("time-open")
        let wheels = app.pickerWheels
        wheels.element(boundBy: 0).adjust(toPickerWheelValue: "3")
        wheels.element(boundBy: 1).adjust(toPickerWheelValue: "45")
        shot("time-chosen")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testTimeUnchanged() {
        let app = launch("time")
        tap(app, "Done", timeout: 30)
        Thread.sleep(forTimeInterval: 3)
    }

    func testDateTime() {
        let app = launch("datetime")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        shot("datetime-open")
        tapContaining(app, "March 10")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testMonth() {
        let app = launch("month")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        tapContaining(app, "March 20")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testWeek() {
        let app = launch("week")
        _ = element(app, "Done").waitForExistence(timeout: 30)
        tapContaining(app, "March 20")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testOption() {
        let app = launch("option")
        _ = element(app, "Cancel").waitForExistence(timeout: 30)
        shot("option-open")
        tap(app, "Pear")  // disabled: the sheet stays
        Thread.sleep(forTimeInterval: 1)
        XCTAssertTrue(element(app, "Apple").exists, "a disabled row closed the sheet")
        tap(app, "Kale")
        Thread.sleep(forTimeInterval: 3)
    }

    func testOptionCancel() {
        let app = launch("option")
        tap(app, "Cancel", timeout: 30)
        Thread.sleep(forTimeInterval: 3)
    }

    func testOptionSwipe() {
        let app = launch("option")
        _ = element(app, "Cancel").waitForExistence(timeout: 30)
        Thread.sleep(forTimeInterval: 2)
        swipeDown(app)
        Thread.sleep(forTimeInterval: 3)
    }

    func testOptionsMany() {
        let app = launch("optionsmany")
        _ = element(app, "Cancel").waitForExistence(timeout: 30)
        tap(app, "Kale")
        tap(app, "Plum")  // disabled
        tap(app, "Cherry")
        shot("optionsmany-chosen")
        tap(app, "Done")
        Thread.sleep(forTimeInterval: 3)
    }

    func testOptionsManyCancel() {
        let app = launch("optionsmany")
        tap(app, "Cancel", timeout: 30)
        Thread.sleep(forTimeInterval: 3)
    }

    // Closing the colour sheet without a change is backing out.
    func testColorClose() {
        let app = launch("color")
        _ = element(app, "close").waitForExistence(timeout: 30)
        Thread.sleep(forTimeInterval: 2)
        shot("color-open")
        tap(app, "close")
        Thread.sleep(forTimeInterval: 3)
    }

    // A tap on the colour grid changes the colour; closing then returns it.
    func testColorChoose() {
        let app = launch("color")
        _ = element(app, "close").waitForExistence(timeout: 30)
        Thread.sleep(forTimeInterval: 2)
        app.coordinate(withNormalizedOffset: CGVector(dx: 0.5, dy: 0.55)).tap()
        Thread.sleep(forTimeInterval: 1)
        shot("color-chosen")
        tap(app, "close")
        Thread.sleep(forTimeInterval: 3)
    }
}

// Push: the probe registers (`--push register`) or listens (`--push listen`); the check script sends payloads with `simctl push` when a
// test writes its marker file, and reads the probe's log afterwards.
final class PushProofTests: XCTestCase {
    override func setUp() { continueAfterFailure = false }

    private var springboard: XCUIApplication { XCUIApplication(bundleIdentifier: "com.apple.springboard") }

    private func launch(_ mode: String) -> XCUIApplication {
        let app = XCUIApplication(bundleIdentifier: ProcessInfo.processInfo.environment["PROBE_BUNDLE"] ?? "dev.oneplatform.probe")
        app.launchArguments = ["--push", mode]
        app.launch()
        return app
    }

    private func shot(_ name: String) {
        let a = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        a.name = name
        a.lifetime = .keepAlways
        add(a)
        try? XCUIScreen.main.screenshot().pngRepresentation.write(to: URL(fileURLWithPath: "/tmp/oneplatform-push-\(name).png"))
    }

    private func marker(_ name: String) {
        try? "ready".write(toFile: "/tmp/oneplatform-push-\(name).ready", atomically: true, encoding: .utf8)
    }

    private func allowIfAsked() {
        let allow = springboard.alerts.buttons["Allow"]
        if allow.waitForExistence(timeout: 20) { allow.tap() }
    }

    // First run on a fresh install: the permission prompt, then the registration's answer.
    func testPushRegister() {
        _ = launch("register")
        allowIfAsked()
        Thread.sleep(forTimeInterval: 8)
        shot("register")
    }

    // The app is in front when the push arrives; its banner is tapped.
    func testPushForeground() {
        _ = launch("register")
        allowIfAsked()
        Thread.sleep(forTimeInterval: 4)
        marker("foreground")
        let banner = springboard.otherElements["Notification"].firstMatch
        XCTAssertTrue(banner.waitForExistence(timeout: 60), "no banner")
        shot("foreground-banner")
        banner.tap()
        Thread.sleep(forTimeInterval: 4)
    }

    // The app is not running when the push arrives; tapping its banner starts it.
    func testPushColdStart() {
        let app = launch("listen")
        Thread.sleep(forTimeInterval: 4)
        app.terminate()
        marker("cold")
        let banner = springboard.otherElements["Notification"].firstMatch
        XCTAssertTrue(banner.waitForExistence(timeout: 60), "no banner")
        shot("cold-banner")
        banner.tap()
        Thread.sleep(forTimeInterval: 8)
        shot("cold-opened")
    }
}
