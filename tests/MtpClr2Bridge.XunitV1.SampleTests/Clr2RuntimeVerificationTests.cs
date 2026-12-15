using System;
using Xunit;
using Xunit.Extensions;

namespace MtpClr2Bridge.XunitV1.SampleTests;

public class Clr2RuntimeVerificationTests
{
    [Fact]
    public void RunsOnClr20()
    {
        Console.WriteLine("CLR Version: " + Environment.Version);
        Console.WriteLine("Process Bitness: " + (IntPtr.Size * 8) + "-bit");
        Assert.Equal(2, Environment.Version.Major);
    }

    [Fact]
    [Trait("Category", "Smoke")]
    public void BasicArithmeticPasses()
    {
        Assert.Equal(42, 6 * 7);
    }

    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(10, 20, 30)]
    [InlineData(-5, 5, 0)]
    public void TheoryCasesPass(int a, int b, int expected)
    {
        Assert.Equal(expected, a + b);
    }

    [Fact(Skip = "Intentional skip to verify skipped test reporting")]
    public void SkippedFact()
    {
        Assert.True(false);
    }

    [Fact]
    public void ArchitectureMatchesExpectedBitness()
    {
        string? expected = Environment.GetEnvironmentVariable("CLR2_BRIDGE_EXPECTED_ARCH");
        if (string.Equals(expected, "x86", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(4, IntPtr.Size);
        }
        else if (string.Equals(expected, "x64", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal(8, IntPtr.Size);
        }
        else
        {
            Assert.True(IntPtr.Size == 4 || IntPtr.Size == 8);
        }
    }
}
