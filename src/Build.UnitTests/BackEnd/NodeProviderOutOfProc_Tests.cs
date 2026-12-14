// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Tasks;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for NodeProviderOutOfProc, specifically the node over-provisioning detection feature.
    /// </summary>
    public class NodeProviderOutOfProc_Tests
    {
        /// <summary>
        /// Test helper class to expose protected methods for testing.
        /// Uses configurable overrides for testing.
        /// </summary>
        private sealed class TestableNodeProviderOutOfProcBase : NodeProviderOutOfProcBase
        {
            private readonly int _systemWideNodeCount;
            private readonly int? _thresholdOverride;

            public TestableNodeProviderOutOfProcBase(int systemWideNodeCount, int? thresholdOverride = null)
            {
                _systemWideNodeCount = systemWideNodeCount;
                _thresholdOverride = thresholdOverride;
            }

            protected override int GetNodeReuseThreshold()
            {
                // If threshold is overridden, use it; otherwise use base implementation
                return _thresholdOverride ?? base.GetNodeReuseThreshold();
            }

            protected override int CountSystemWideActiveNodes()
            {
                return _systemWideNodeCount;
            }

            public bool[] TestDetermineNodesForReuse(int nodeCount, bool enableReuse)
            {
                return DetermineNodesForReuse(nodeCount, enableReuse);
            }

            public int TestGetNodeReuseThreshold()
            {
                return GetNodeReuseThreshold();
            }

            public IList<NodeContext> TestGetNodes(
                IBuildComponentHost componentHost,
                NodeLaunchData launchData,
                int nextNodeId,
                INodePacketFactory factory)
            {
                ComponentHost = componentHost;
                return GetNodes(launchData, nextNodeId, factory, _ => { }, _ => { }, 1);
            }
        }

        private sealed class FakeNodeLauncher : INodeLauncher, IBuildComponent
        {
            private readonly Func<Process> _startProcess;

            public int LaunchCount { get; private set; }

            public FakeNodeLauncher(Func<Process> startProcess) => _startProcess = startProcess;

            public Process Start(NodeLaunchData launchData, int nodeId)
            {
                LaunchCount++;
                return _startProcess();
            }

            public void InitializeComponent(IBuildComponentHost host) { }

            public void ShutdownComponent() { }
        }

        private sealed class FakeComponentHost : IBuildComponentHost
        {
            private readonly INodeLauncher _nodeLauncher;

            public FakeComponentHost(INodeLauncher nodeLauncher) => _nodeLauncher = nodeLauncher;

            public string Name => nameof(FakeComponentHost);

            public BuildParameters BuildParameters { get; } = new();

            public LegacyThreadingData LegacyThreadingData { get; } = new();

            public ILoggingService LoggingService => null;

            public void RegisterFactory(BuildComponentType factoryType, BuildComponentFactoryDelegate factory) { }

            public IBuildComponent GetComponent(BuildComponentType type)
                => type == BuildComponentType.NodeLauncher ? (IBuildComponent)_nodeLauncher : null;

            public TComponent GetComponent<TComponent>(BuildComponentType type) where TComponent : IBuildComponent
                => (TComponent)GetComponent(type);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenReuseDisabled_AllNodesShouldTerminate()
        {
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: false);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenThresholdIsZero_AllNodesShouldTerminate()
        {
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 0);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenUnderThreshold_AllNodesShouldBeReused()
        {
            // System has 3 nodes total, threshold is 4, so we're under the limit
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 3, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == true);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenAtThreshold_AllNodesShouldBeReused()
        {
            // System has 4 nodes total, threshold is 4, so we're at the limit
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 4, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 4, enableReuse: true);
            
            result.Length.ShouldBe(4);
            result.ShouldAllBe(shouldReuse => shouldReuse == true);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenOverThreshold_ExcessNodesShouldTerminate()
        {
            // System has 10 nodes total, threshold is 4
            // This instance has 3 nodes
            // We should keep 0 nodes from this instance (since 10 - 3 = 7, which is already > threshold)
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 10, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            result.ShouldAllBe(shouldReuse => shouldReuse == false);
        }

        [Fact]
        public void DetermineNodesForReuse_WhenSlightlyOverThreshold_SomeNodesShouldBeReused()
        {
            // System has 6 nodes total, threshold is 4
            // This instance has 3 nodes
            // Other instances have 6 - 3 = 3 nodes
            // We need to reduce by 2 nodes to reach threshold
            // So we should keep 1 node from this instance
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 6, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 3, enableReuse: true);
            
            result.Length.ShouldBe(3);
            // First node should be reused, others should terminate
            result[0].ShouldBeTrue();
            result[1].ShouldBeFalse();
            result[2].ShouldBeFalse();
        }

        [Fact]
        public void DetermineNodesForReuse_WithSingleNode_BehavesCorrectly()
        {
            // System has 5 nodes total, threshold is 4
            // This instance has 1 node
            // We're over threshold, but only by 1
            // We should terminate this node since others already meet threshold
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 5, thresholdOverride: 4);
            
            bool[] result = provider.TestDetermineNodesForReuse(nodeCount: 1, enableReuse: true);
            
            result.Length.ShouldBe(1);
            result[0].ShouldBeFalse();
        }

        [Fact]
        public async Task StartNewNode_TerminatesOrphanedChildAndStopsRetrying_OnHandshakeMismatch()
        {
            List<Process> launchedProcesses = [];
            List<NamedPipeServerStream> pipeServers = [];
            List<Task> serverTasks = [];

            try
            {
                var launcher = new FakeNodeLauncher(() =>
                {
                    ProcessStartInfo psi = NativeMethodsShared.IsWindows
                        ? new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
                        : new ProcessStartInfo("/bin/sleep", "60");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;

                    Process proc = Process.Start(psi);
                    launchedProcesses.Add(proc);

                    string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(proc.Id);
                    var pipeServer = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 1024,
                        outBufferSize: 1024);
                    pipeServers.Add(pipeServer);

                    // Simulate a child TaskHost rejecting handshake part 2 (salt mismatch)
                    // and then staying alive waiting for another connection.
                    serverTasks.Add(Task.Run(() =>
                    {
                        pipeServer.WaitForConnection();
                        byte[] handshakeBytes = new byte[4 * 7 + 8];
                        _ = pipeServer.Read(handshakeBytes, 0, handshakeBytes.Length);
                        pipeServer.WriteIntForHandshake(2);
                        pipeServer.Flush();
                    }));

                    // Return a separate Process handle so the test can still inspect HasExited after
                    // StartNewNode disposes its Process instance.
                    return Process.GetProcessById(proc.Id);
                });

                var host = new FakeComponentHost(launcher);
                var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 0);
                var launchData = new NodeLaunchData(
                    MSBuildLocation: "fake.exe",
                    CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                    Handshake: new Handshake(HandshakeOptions.TaskHost));

                IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());

                nodes.Count.ShouldBe(0);
                launcher.LaunchCount.ShouldBe(1, "Deterministic handshake mismatch should not retry 10 times.");
                launchedProcesses.Count.ShouldBe(1);
                launchedProcesses[0].WaitForExit(5000).ShouldBeTrue("Orphaned child process should be terminated on handshake mismatch.");

                await Task.WhenAll(serverTasks);
            }
            finally
            {
                foreach (NamedPipeServerStream pipeServer in pipeServers)
                {
                    pipeServer.Dispose();
                }

                foreach (Process proc in launchedProcesses)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill();
                        }
                    }
                    catch
                    {
                    }

                    proc.Dispose();
                }
            }
        }

        [Fact]
        public void StartNewNode_CancelsPipeConnectWhenChildExitsImmediately()
        {
            var launcher = new FakeNodeLauncher(() =>
            {
                ProcessStartInfo psi = NativeMethodsShared.IsWindows
                    ? new ProcessStartInfo("cmd.exe", "/c exit 1")
                    : new ProcessStartInfo("/bin/sh", "-c \"exit 1\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                return Process.Start(psi);
            });

            var host = new FakeComponentHost(launcher);
            var provider = new TestableNodeProviderOutOfProcBase(systemWideNodeCount: 0);
            var launchData = new NodeLaunchData(
                MSBuildLocation: "fake.exe",
                CommandLineArgs: "/nologo /nodemode:2 /nodereuse:False",
                Handshake: new Handshake(HandshakeOptions.TaskHost));

            Stopwatch sw = Stopwatch.StartNew();
            IList<NodeProviderOutOfProcBase.NodeContext> nodes = provider.TestGetNodes(host, launchData, 1, new NodePacketFactory());
            sw.Stop();

            nodes.Count.ShouldBe(0);
            // Without process-exit cancellation, 10 retries * 30s timeout = 5 minutes.
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
        }
    }
}
