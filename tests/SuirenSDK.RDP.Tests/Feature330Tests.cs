using SuirenSDK.RDP;

internal static class Feature330Tests
{
    internal static async Task Run()
    {
        var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new RdpRecoveryPolicy { WaitForNetworkAsync = ct => online.Task, StabilizationDelay = TimeSpan.Zero };
        int calls=0;
        var pending=policy.RunAsync(ct=>Task.FromResult(++calls),default);
        McsTests.Check(calls==0,"Recovery blocks on VPN readiness");
        online.SetResult();
        McsTests.Check(await pending==1 && calls==1,"Recovery opens once after resume");
        try { await policy.RunAsync<int>(_=>{calls++;throw new RdpException(RdpError.Authentication);},default); throw new Exception(); }
        catch(RdpException e){McsTests.Check(calls==2 && e.Error==RdpError.Authentication,"Authentication is never retried");}
        var slow=policy with { Timeout=TimeSpan.FromMilliseconds(80), WaitForNetworkAsync=_=>new TaskCompletionSource().Task };
        try { await slow.RunAsync(_=>Task.FromResult(++calls),default);throw new Exception(); }
        catch(RdpException e){McsTests.Check(e.Error==RdpError.Timeout && calls==2 && e.FailureReport?.FailureCode==RdpFailureCode.Timeout,"Readiness deadline prevents late authentication");}
        var mcs = new McsConnection(new ScriptedStream([]),1010,1007);
        var options = new RdpClientOptions{KerberosOnly=true};
        var old=new RdpSession(new(mcs,1,1002,new(200,200,16)),new(mcs),options:options,host:"server.example.org");
        await using var manager = new RdpSessionManager();
        Guid id=manager.Add(old);
        await ManagerTests.LoseAsync(old);
        try { await manager.RecoverAsync(id,new(),policy,ct=>throw new Exception()); throw new Exception(); }
        catch(InvalidOperationException){McsTests.Check(!manager.Snapshot().Single().IsReconnecting,"Cannot weaken original authentication on recovery");}
        try { await manager.RecoverAsync(id,options,policy,ct=>throw new OperationCanceledException(ct)); throw new Exception(); }
        catch(OperationCanceledException){McsTests.Check(manager.Get(id)==old,"Cancelled sign-in retains stable session id");}
        try { (options with { TcpRetryDelay=TimeSpan.Zero }).Validate(); throw new Exception(); }
        catch(ArgumentOutOfRangeException){McsTests.Check(true,"TCP retry delay is bounded");}
    }
}
