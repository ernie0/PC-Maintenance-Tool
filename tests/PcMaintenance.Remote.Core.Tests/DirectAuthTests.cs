using System.Net;
using System.Net.Sockets;
using PcMaintenance.Remote.Core.Protocol;
using PcMaintenance.Remote.Core.Transport;

namespace PcMaintenance.Remote.Core.Tests;

public class DirectAuthTests
{
    private static async Task<(SecureSession Controller, SecureSession Agent)> ConnectedSessionsAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            var server = await acceptTask;
            var controllerTask = SecureSession.HandshakeAsync(client.GetStream(), isInitiator: true);
            var agentTask = SecureSession.HandshakeAsync(server.GetStream(), isInitiator: false);
            await Task.WhenAll(controllerTask, agentTask);
            return (await controllerTask, await agentTask);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Request_and_response_round_trip()
    {
        var request = new DirectAuthRequest { AdminName = "資訊人員", Password = "123456" };
        Assert.True(DirectAuth.TryDecodeRequest(DirectAuth.EncodeRequest(request), out var decodedRequest));
        Assert.Equal(request, decodedRequest);

        var response = new DirectAuthResponse { Status = DirectAuthStatus.Accepted, ResumeTicket = "AB" };
        Assert.True(DirectAuth.TryDecodeResponse(DirectAuth.EncodeResponse(response), out var decodedResponse));
        Assert.Equal(response, decodedResponse);
    }

    [Fact]
    public void Garbage_payload_is_not_decoded()
    {
        Assert.False(DirectAuth.TryDecodeRequest([], out _));
        Assert.False(DirectAuth.TryDecodeRequest("not json"u8.ToArray(), out _));
        Assert.False(DirectAuth.TryDecodeResponse("{}"u8.ToArray(), out _)); // 缺 status
    }

    [Fact]
    public async Task Accepted_after_waiting_returns_ticket_and_agent_sees_request()
    {
        var (controller, agent) = await ConnectedSessionsAsync();
        using (controller)
        using (agent)
        {
            var serve = DirectAuth.ServeAsync(agent, async (req, notifyWaiting, ct) =>
            {
                await notifyWaiting();
                return req.Password == "654321" ? DirectAuthDecision.Accepted("TICKET") : DirectAuthDecision.Rejected("密碼錯誤");
            });

            int waits = 0;
            var outcome = await DirectAuth.AuthenticateAsync(controller,
                new DirectAuthRequest { AdminName = "王小明", Password = "654321" }, () => waits++);

            var (request, decision) = await serve;
            Assert.Equal("TICKET", outcome.ResumeTicket);
            Assert.Null(outcome.PendingFrame);
            Assert.Equal(1, waits);
            Assert.True(decision.Accept);
            Assert.Equal("王小明", request!.AdminName);
        }
    }

    [Fact]
    public async Task Rejection_reason_reaches_controller()
    {
        var (controller, agent) = await ConnectedSessionsAsync();
        using (controller)
        using (agent)
        {
            var serve = DirectAuth.ServeAsync(agent, (_, _, _) => Task.FromResult(DirectAuthDecision.Rejected("密碼錯誤")));
            var ex = await Assert.ThrowsAsync<DirectAuthRejectedException>(() =>
                DirectAuth.AuthenticateAsync(controller, new DirectAuthRequest { Password = "000000" }));
            Assert.Equal("密碼錯誤", ex.Message);
            Assert.False((await serve).Decision.Accept);
        }
    }

    [Fact]
    public async Task Old_agent_that_streams_immediately_is_accepted_and_first_frame_is_kept()
    {
        var (controller, agent) = await ConnectedSessionsAsync();
        using (controller)
        using (agent)
        {
            // 0.1.0 被控端：不讀驗證框，交握後直接送螢幕清單。
            byte[] monitorList = [1, 2, 3];
            await agent.SendAsync(FrameType.MonitorList, monitorList);

            var outcome = await DirectAuth.AuthenticateAsync(controller, new DirectAuthRequest { Password = "123456" });
            Assert.Null(outcome.ResumeTicket);
            Assert.NotNull(outcome.PendingFrame);
            Assert.Equal(FrameType.MonitorList, outcome.PendingFrame!.Value.Type);
            Assert.Equal(monitorList, outcome.PendingFrame.Value.Payload);
        }
    }

    [Fact]
    public async Task Agent_rejects_controller_that_sends_no_auth_frame()
    {
        var (controller, agent) = await ConnectedSessionsAsync();
        using (controller)
        using (agent)
        {
            bool decided = false;
            var (request, decision) = await DirectAuth.ServeAsync(agent,
                (_, _, _) => { decided = true; return Task.FromResult(DirectAuthDecision.Accepted(null)); },
                firstFrameTimeout: TimeSpan.FromMilliseconds(200));

            Assert.Null(request);
            Assert.False(decision.Accept);
            Assert.False(decided);
            // 控制端仍收得到拒絕原因
            var frame = await controller.ReceiveAsync();
            Assert.Equal(FrameType.Auth, frame!.Value.Type);
            Assert.True(DirectAuth.TryDecodeResponse(frame.Value.Payload, out var response));
            Assert.Equal(DirectAuthStatus.Rejected, response.Status);
        }
    }

    [Fact]
    public async Task Agent_rejects_when_first_frame_is_not_auth()
    {
        var (controller, agent) = await ConnectedSessionsAsync();
        using (controller)
        using (agent)
        {
            await controller.SendAsync(FrameType.Input, new byte[] { 1 });
            var (request, decision) = await DirectAuth.ServeAsync(agent, (_, _, _) => Task.FromResult(DirectAuthDecision.Accepted(null)));
            Assert.Null(request);
            Assert.False(decision.Accept);
        }
    }
}
