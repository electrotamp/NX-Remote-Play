using NXRemotePlay.Protocol;
using System;
using System.Threading;
using System.Threading.Tasks;
namespace NxRemotePlay.Client.Bridge;
internal interface IBridgeOwnerClient : IDisposable
{
    string ServerHost { get; }
    // How far the server's clock is ahead of this computer's (zero when it cannot tell): challenge lifetimes are judged on the server's clock.
    TimeSpan ServerClockOffset => TimeSpan.Zero;
    // Slack for a server whose clock cannot be read (the native connection sends only absolute times): a computer's clock a little off must not refuse its challenges.
    TimeSpan ClockTolerance => TimeSpan.Zero;
    Task<BridgeChallengeReply> Challenge(BridgeChallengeRequest request, CancellationToken cancel);
    Task<BridgeRouteReply> Apply(BridgeProofRequest request, CancellationToken cancel);
}
