import SwiftUI
import WidgetKit

/// Small-size vector mark of the Octopus mascot (head, headphones, four arms) on a 100 x 100 grid.
/// The full-color mascot is illegible at widget and Dynamic Island sizes, so only its silhouette is kept.
/// Android draws the same shape: Resources/drawable/octopus_status_*.xml and ic_stat_octopus.xml.
struct OctopusMark: View {
    @Environment(\.colorScheme) private var colorScheme
    let size: CGFloat
    /// One color with the eyes cut out, for surfaces that only keep the alpha channel.
    let monochrome: Bool

    var body: some View {
        let bodyColor = monochrome ? Color.white : Color(red: 0.98, green: 0.51, blue: 0.13)
        // Cream headphones vanish on a light widget, so they turn brown there.
        let headphoneColor = monochrome
            ? Color.white
            : colorScheme == .dark
                ? Color(red: 1.0, green: 0.93, blue: 0.83)
                : Color(red: 0.50, green: 0.31, blue: 0.25)

        Canvas { context, canvas in
            context.scaleBy(x: canvas.width / 100, y: canvas.height / 100)

            var arms = Path()
            for side in [CGFloat(-1), 1] {
                func point(_ dx: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: 50 + side * dx, y: y) }
                arms.move(to: point(16, 60))
                arms.addCurve(to: point(41, 72), control1: point(20, 82), control2: point(40, 90))
                arms.move(to: point(8, 62))
                arms.addCurve(to: point(21, 92), control1: point(8, 80), control2: point(11, 92))
            }
            context.stroke(arms, with: .color(bodyColor), style: StrokeStyle(lineWidth: 12, lineCap: .round))

            var head = Path(ellipseIn: CGRect(x: 23, y: 13, width: 54, height: 54))
            head.addRoundedRect(in: CGRect(x: 27, y: 42, width: 46, height: 30), cornerSize: CGSize(width: 12, height: 12))
            context.fill(head, with: .color(bodyColor))

            var band = Path()
            band.addArc(center: CGPoint(x: 50, y: 40), radius: 34, startAngle: .degrees(180), endAngle: .degrees(0), clockwise: false)
            context.stroke(band, with: .color(headphoneColor), style: StrokeStyle(lineWidth: 6, lineCap: .round))
            for x in [CGFloat(9), 77] {
                let cup = Path(roundedRect: CGRect(x: x, y: 33, width: 14, height: 24), cornerRadius: 7)
                context.fill(cup, with: .color(headphoneColor))
            }

            if monochrome { context.blendMode = .destinationOut }
            for x in [CGFloat(35), 55] {
                let eye = Path(ellipseIn: CGRect(x: x, y: 37, width: 10, height: 15))
                context.fill(eye, with: .color(monochrome ? .black : Color(red: 0.16, green: 0.08, blue: 0.04)))
            }
        }
        .frame(width: size, height: size)
    }
}

/// The mascot mark with a stage badge in its corner. Stages differ in shape as well as color; an unknown stage
/// (idle) has no badge.
struct OctopusStatusIcon: View {
    @Environment(\.widgetRenderingMode) private var renderingMode

    let stage: String
    /// Total width and height, badge included: a wider icon makes the system squeeze or clip the island's compact view.
    let size: CGFloat

    static func color(for stage: String) -> Color? {
        switch stage {
        case "waiting_approval": return Color(red: 0.96, green: 0.62, blue: 0.04)
        case "error": return Color(red: 0.94, green: 0.27, blue: 0.27)
        case "completed": return Color(red: 0.13, green: 0.77, blue: 0.37)
        case "running": return Color(red: 0.22, green: 0.74, blue: 0.97)
        default: return nil
        }
    }

    private static func badgeSymbol(for stage: String) -> String {
        switch stage {
        case "waiting_approval": return "hand.raised.fill"
        case "error": return "exclamationmark"
        case "completed": return "checkmark"
        default: return "play.fill"
        }
    }

    var body: some View {
        // The lock screen and tinted home screens keep only alpha: colors would merge into one blob there.
        let monochrome = renderingMode != .fullColor

        if let color = Self.color(for: stage) {
            let badge = size * 0.46
            let gap = max(1, size * 0.05)

            ZStack(alignment: .topLeading) {
                OctopusMark(size: size * 0.9, monochrome: monochrome)
                // The cut-out ring keeps the badge readable on any background.
                Circle()
                    .fill(.black)
                    .frame(width: badge + gap * 2, height: badge + gap * 2)
                    .offset(x: size - badge - gap, y: size - badge - gap)
                    .blendMode(.destinationOut)
            }
            .frame(width: size, height: size, alignment: .topLeading)
            .compositingGroup()
            .overlay(alignment: .bottomTrailing) {
                Circle()
                    .fill(monochrome ? .white : color)
                    .frame(width: badge, height: badge)
                    .overlay {
                        Image(systemName: Self.badgeSymbol(for: stage))
                            .font(.system(size: badge * 0.62, weight: .heavy))
                            .foregroundStyle(monochrome ? .black : .black.opacity(0.85))
                            .blendMode(monochrome ? .destinationOut : .normal)
                    }
                    .compositingGroup()
            }
        } else {
            OctopusMark(size: size, monochrome: monochrome)
        }
    }
}
