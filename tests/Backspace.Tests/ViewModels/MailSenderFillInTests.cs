using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>Only a sender Backspace filled in by itself may be cleared when
/// the email route changes; an address the person typed never is
/// (owner, 9 December 2026).</summary>
public class MailSenderFillInTests
{
    [Theory]
    [InlineData("onboarding@resend.dev")]
    [InlineData(" Onboarding@Resend.dev ")]
    [InlineData("backspace@sandboxabc123.mailgun.org")]
    [InlineData("BACKSPACE@sandbox0f9e.mailgun.org")]
    public void Filled_in_senders_are_recognised(string from)
        => Assert.True(SettingsViewModel.IsFilledInSender(from));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("me@example.test")]
    [InlineData("backspace@mg.example.test")]
    [InlineData("alerts@sandboxabc123.mailgun.org")]
    [InlineData("backspace@sandboxabc123.mailgun.org.evil.test")]
    [InlineData("onboarding@resend.dev.example.test")]
    public void Typed_senders_are_not(string? from)
        => Assert.False(SettingsViewModel.IsFilledInSender(from));
}
