// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace System.Threading;

internal sealed partial class LowLevelLifoSemaphore
{
#pragma warning disable IDE0060 // Remove unused parameter otherWorkers, it only matters to a thread that spins.
    private static bool WaitSlow(int timeoutMs, int otherWorkers, out ClaimFeedback feedback)
#pragma warning restore IDE0060
    {
        feedback = default;
        TimeoutHelper.WaitForTimeout(timeoutMs, default);
        return false;
    }
}
