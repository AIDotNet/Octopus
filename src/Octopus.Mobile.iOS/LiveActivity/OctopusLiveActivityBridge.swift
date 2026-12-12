import ActivityKit
import Foundation

/// Native C-ABI bridge called by C# IosLiveStatusPlatform via [DllImport("__Internal")].
/// Starts, updates, and dismisses the single active Octopus Dynamic Island / Lock Screen Live Activity.

@_cdecl("octopus_live_activity_is_supported")
public func octopus_live_activity_is_supported() -> Int32 {
    if #available(iOS 16.2, *) {
        return ActivityAuthorizationInfo().areActivitiesEnabled ? 1 : 0
    }
    return 0
}

@_cdecl("octopus_live_activity_upsert")
public func octopus_live_activity_upsert(
    _ stagePtr: UnsafePointer<CChar>?,
    _ runningCount: Int32,
    _ pendingApprovalCount: Int32,
    _ errorCount: Int32,
    _ headlinePtr: UnsafePointer<CChar>?,
    _ subtitlePtr: UnsafePointer<CChar>?,
    _ shortChipPtr: UnsafePointer<CChar>?,
    _ progressPercent: Int32,
    _ isIndeterminate: Int32,
    _ startedAtUnixSec: Double,
    _ deepLinkPtr: UnsafePointer<CChar>?
) {
    guard #available(iOS 16.2, *) else { return }

    let stage = stagePtr.map { String(cString: $0) } ?? "running"
    let headline = headlinePtr.map { String(cString: $0) } ?? "Octopus"
    let subtitle = subtitlePtr.map { String(cString: $0) } ?? ""
    let shortChipText = shortChipPtr.map { String(cString: $0) } ?? ""
    let deepLinkUri = deepLinkPtr.map { String(cString: $0) } ?? "octopus://activity"

    let state = OctopusLiveActivityAttributes.ContentState(
        stage: stage,
        runningCount: Int(max(0, runningCount)),
        pendingApprovalCount: Int(max(0, pendingApprovalCount)),
        errorCount: Int(max(0, errorCount)),
        headline: headline,
        subtitle: subtitle,
        shortChipText: shortChipText,
        progressPercent: Int(min(100, max(0, progressPercent))),
        isIndeterminate: isIndeterminate != 0,
        startedAtUnixSec: startedAtUnixSec,
        deepLinkUri: deepLinkUri
    )

    Task { @MainActor in
        let auth = ActivityAuthorizationInfo()
        guard auth.areActivitiesEnabled else { return }

        let content = ActivityContent(state: state, staleDate: Date().addingTimeInterval(60 * 30))
        let existing = Activity<OctopusLiveActivityAttributes>.activities

        if let active = existing.first {
            await active.update(content)
            // Keep strictly one active island capsule.
            if existing.count > 1 {
                for extra in existing.dropFirst() {
                    await extra.end(nil, dismissalPolicy: .immediate)
                }
            }
            return
        }

        let attributes = OctopusLiveActivityAttributes(channelId: "octopus.fleet")
        do {
            let started = try Activity<OctopusLiveActivityAttributes>.request(
                attributes: attributes,
                content: content,
                pushType: nil
            )
            NSLog("[OctopusLiveActivity] Started Live Activity id=%@ stage=%@ headline=%@", started.id, state.stage, state.headline)
        } catch {
            NSLog("[OctopusLiveActivity] Failed to start Live Activity: %@", error.localizedDescription)
        }
    }
}

@_cdecl("octopus_live_activity_clear")
public func octopus_live_activity_clear() {
    guard #available(iOS 16.2, *) else { return }

    Task { @MainActor in
        for activity in Activity<OctopusLiveActivityAttributes>.activities {
            await activity.end(nil, dismissalPolicy: .immediate)
        }
    }
}
