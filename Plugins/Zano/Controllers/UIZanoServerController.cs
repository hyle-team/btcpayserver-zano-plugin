using System;
using System.Collections.Generic;
using System.Linq;

using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Zano.Controllers
{
    // Where a server admin reviews the payments the blast-radius cap holds, and accepts
    // their loss. Approving marks nothing here: the payment listener does that on a later
    // pass, and only for payments it still finds missing.
    [Route(ZanoUnaccountingHold.ReviewPath)]
    [Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public class UIZanoServerController : Controller
    {
        // Below the form's value limit (1024). More are approved in several rounds.
        internal const int MaxPaymentsPerForm = 500;

        private readonly ZanoUnaccountingHold _hold;
        private readonly ILogger<UIZanoServerController> _logger;

        public UIZanoServerController(ZanoUnaccountingHold hold, ILogger<UIZanoServerController> logger)
        {
            _hold = hold;
            _logger = logger;
        }

        [HttpGet("")]
        public IActionResult HeldPayments()
        {
            var held = _hold.GetHeld(DateTimeOffset.UtcNow);
            return View("/Views/Zano/HeldPayments.cshtml", new HeldPaymentsViewModel
            {
                Limit = ZanoListener.MaxUnaccountedPerPass,
                ToReview = held.Where(h => !h.Approved).Select(h => h.Payment).Take(MaxPaymentsPerForm).ToList(),
                ToReviewTotal = held.Count(h => !h.Approved),
                Approved = held.Where(h => h.Approved).Select(h => h.Payment).ToList()
            });
        }

        // paymentKeys are the payments the admin was shown. Payments that joined the hold
        // since then are not among them and stay on hold.
        [HttpPost("")]
        [ValidateAntiForgeryToken]
        public IActionResult ApproveHeldPayments([FromForm] string[] paymentKeys)
        {
            if (paymentKeys is null || paymentKeys.Length == 0)
            {
                return BadRequest();
            }
            var result = _hold.Approve(paymentKeys, User.Identity?.Name, DateTimeOffset.UtcNow);
            if (result.Approved > 0)
            {
                _logger.LogWarning(
                    "Zano reconciliation: server admin {User} accepted the loss of {Count} held payments; {StillHeld} others stay on hold. They are marked Unaccounted if the next checks still find them missing",
                    User.Identity?.Name, result.Approved, result.StillHeld);
            }
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = result.Approved > 0 ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Info,
                Message = Describe(result)
            });
            return RedirectToAction(nameof(HeldPayments));
        }

        internal static string Describe(ZanoUnaccountingHold.ApprovalResult result)
        {
            var parts = new List<string>();
            if (result.Approved > 0)
            {
                parts.Add($"Loss accepted for {Payments(result.Approved)}. Each is checked again on the next poll and marked only if it is still missing.");
            }
            if (result.AlreadyApproved > 0)
            {
                parts.Add($"Already accepted: {Payments(result.AlreadyApproved)}.");
            }
            if (result.NoLongerHeld > 0)
            {
                parts.Add($"No longer on hold, nothing done: {Payments(result.NoLongerHeld)}.");
            }
            if (result.StillHeld > 0)
            {
                parts.Add($"Not part of this approval and still on hold: {Payments(result.StillHeld)}.");
            }
            return string.Join(" ", parts);

            static string Payments(int count) => count == 1 ? "1 payment" : $"{count} payments";
        }

        public class HeldPaymentsViewModel
        {
            public int Limit { get; set; }
            public List<ZanoHeldPayment> ToReview { get; set; } = [];
            public int ToReviewTotal { get; set; }
            public List<ZanoHeldPayment> Approved { get; set; } = [];
        }
    }
}