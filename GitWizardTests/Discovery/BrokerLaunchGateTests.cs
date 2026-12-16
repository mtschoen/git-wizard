namespace GitWizardTests.Discovery;

public class BrokerLaunchGateTests
{
    [Test]
    public void OutsideAPass_EveryCallReachesTheLauncher()
    {
        var calls = 0;
        var gate = new BrokerLaunchGate(_ => { calls++; return false; });

        gate.Launch("a");
        gate.Launch("b");

        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public void InAPass_AfterADecline_LaterCallsFailWithoutLaunching()
    {
        var calls = 0;
        var gate = new BrokerLaunchGate(_ => { calls++; return false; });
        gate.BeginPass();

        var results = new[] { gate.Launch("a"), gate.Launch("b"), gate.Launch("c") };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.All.False);
            Assert.That(calls, Is.EqualTo(1));
        }
    }

    [Test]
    public void InAPass_AfterALaunchThatNeverConnected_LaterCallsReportTheTimeoutCause()
    {
        var calls = 0;
        var gate = new BrokerLaunchGate(_ => { calls++; return true; });
        gate.BeginPass();
        gate.Launch("a");

        var failure = Assert.Throws<TimeoutException>(() => gate.Launch("b"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Message, Does.Contain("never connected"));
            Assert.That(calls, Is.EqualTo(1));
        }
    }

    [Test]
    public void EndingAPass_LetsTheNextActionPromptOnceMore_AndABeginResetsTheOutcome()
    {
        var calls = 0;
        var gate = new BrokerLaunchGate(_ => { calls++; return false; });
        gate.BeginPass();
        gate.Launch("a");
        gate.EndPass();

        gate.Launch("b");
        gate.BeginPass();
        gate.Launch("c");
        gate.Launch("d");

        Assert.That(calls, Is.EqualTo(3));
    }

    [Test]
    public void ANestedPass_KeepsTheOutcome_AndOnlyTheOutermostEndReturnsToPassThrough()
    {
        var calls = 0;
        var gate = new BrokerLaunchGate(_ => { calls++; return false; });
        gate.BeginPass();
        gate.Launch("a");
        gate.BeginPass();
        gate.Launch("b");
        gate.EndPass();
        gate.Launch("c");
        Assert.That(calls, Is.EqualTo(1));

        gate.EndPass();
        gate.Launch("d");

        Assert.That(calls, Is.EqualTo(2));
    }
}
