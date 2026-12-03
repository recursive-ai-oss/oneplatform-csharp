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
