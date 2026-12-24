using System.Net;
using System.Text;
using Octopus.Mobile.Teams;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileTeamInboxTests
{
    [Fact]
    public async Task MobileTeamCoordinator_AndInbox_AggregateApprovals_ResolveOneTap_AndRegisterPush()
    {
        var approvalResolved = false;
        var budgetReviewed = false;
        var pushRegistered = false;

        using var handler = new StubHandler(req =>
        {
            var key = $"{req.Method.Method} {req.RequestUri!.PathAndQuery}";
            if (key == "GET /v1/teams")
            {
                return Json("""{"teams":[{"id":"tm_mob","name":"Mobile Eng","slug":"mobile-eng","roleKey":"lead","planId":"team_business"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/cloud/machines")
            {
                return Json("""{"machines":[{"id":"cm_1","teamId":"tm_mob","name":"cloud-1","state":"running","online":true,"effectiveAccessLevel":"maintainer"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/hosts")
            {
                return Json("""{"hosts":[{"id":"th_1","teamId":"tm_mob","deviceId":"dev_1","name":"mac-mini-ci","status":"active","effectiveAccessLevel":"operator","online":true,"tags":[],"createdAt":"2026-12-14T00:00:00Z"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/presence")
            {
                return Json("""{"members":[{"accountId":"acc_1","displayName":"Alice","status":"busy","activeHostName":"mac-mini-ci","updatedAt":"2026-12-14T00:00:00Z"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/sessions")
            {
                return Json("""{"sessions":[{"id":"ts_1","teamId":"tm_mob","hostKind":"self_hosted_host","hostId":"th_1","hostDeviceId":"dev_1","sessionId":"s1","title":"Deploy fix","ownerAccountId":"acc_1","activeDriverAccountId":"acc_1","visibility":"team_collaborative","status":"waiting_approval","pendingApprovalCount":1,"handoffEpoch":0,"lastActivityAt":"2026-12-14T00:00:00Z","createdAt":"2026-12-14T00:00:00Z"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/approvals?status=pending")
            {
                return approvalResolved
                    ? Json("""{"approvals":[]}""")
                    : Json("""{"approvals":[{"id":"ap_1","teamId":"tm_mob","sharedSessionId":"ts_1","hostDeviceId":"dev_1","sessionId":"s1","toolCallId":"tc_1","toolName":"bash","summary":"kubectl apply","riskLevel":"critical","requestedByAccountId":"acc_1","status":"pending","createdAt":"2026-12-14T00:00:00Z"}]}""");
            }
            if (key == "GET /v1/teams/tm_mob/budget-requests?status=pending")
            {
                return budgetReviewed
                    ? Json("""{"requests":[]}""")
                    : Json("""{"requests":[{"id":"br_1","teamId":"tm_mob","accountId":"acc_1","periodKind":"day","requestedMicros":10000000,"reason":"Debug prod","status":"pending","createdAt":"2026-12-14T00:00:00Z"}]}""");
            }
            if (key == "POST /v1/teams/tm_mob/approvals/ap_1/resolve")
            {
                approvalResolved = true;
                return Json("""{"id":"ap_1","teamId":"tm_mob","sharedSessionId":"ts_1","hostDeviceId":"dev_1","sessionId":"s1","toolCallId":"tc_1","toolName":"bash","summary":"kubectl apply","riskLevel":"critical","requestedByAccountId":"acc_1","status":"approved","decidedByAccountId":"acc_lead","createdAt":"2026-12-14T00:00:00Z"}""");
            }
            if (key == "POST /v1/teams/tm_mob/budget-requests/br_1/review")
            {
                budgetReviewed = true;
                return Json("""{"id":"br_1","teamId":"tm_mob","accountId":"acc_1","periodKind":"day","requestedMicros":10000000,"approvedMicros":10000000,"reason":"Debug prod","status":"approved","createdAt":"2026-12-14T00:00:00Z"}""");
            }
            if (key == "PUT /v1/teams/push-subscriptions")
            {
                pushRegistered = true;
                return Json("""{"ok":true}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var endpoint = new RelayEndpoint(new Uri("https://octoterm.test"), "oa1.mobile_tok");
        var coordinator = new MobileTeamCoordinator(_ => Task.FromResult<RelayEndpoint?>(endpoint), http);
        using var inbox = new TeamInboxViewModel(coordinator);

        await coordinator.RefreshAsync(TestContext.Current.CancellationToken);
        await coordinator.SelectTeamAsync("tm_mob", TestContext.Current.CancellationToken);

        Assert.True(inbox.IsTeamSpace);
        Assert.Equal("Mobile Eng", inbox.ActiveTeamName);
        Assert.Equal(2, inbox.TotalHostsCount);
        Assert.Equal(1, inbox.OnlineCount);
        Assert.Equal(2, inbox.PendingCount);

        // One-tap approve tool call & budget request
        await inbox.PendingItems[0].ApproveCommand.ExecuteAsync(null);
        Assert.True(approvalResolved);
        Assert.Equal(1, inbox.PendingCount);

        await inbox.PendingItems[0].ApproveCommand.ExecuteAsync(null);
        Assert.True(budgetReviewed);
        Assert.Equal(0, inbox.PendingCount);

        // Register APNs push subscription
        Assert.True(await coordinator.RegisterPushTokenAsync("iphone_1", "apns", "apns_token_123", TestContext.Current.CancellationToken));
        Assert.True(pushRegistered);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
