using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class AutomaticMt5PositionMonitorService(
    Mt5MarketDataProvider marketProvider,
    AutomaticMt5OrderJournal journal,
    AutomaticMt5RiskPolicySettingsService policySettings,
    AutomaticMt5ActionLog actionLog,
    ILogger<AutomaticMt5PositionMonitorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        var nextPerformanceScan = DateTimeOffset.MinValue;
        do
        {
            try
            {
                var openPositions = await marketProvider.GetOpenPositionsAsync(stoppingToken);
                if (!openPositions.Available)
                {
                    logger.LogWarning("Automatic position monitor skipped a cycle: {Message}", openPositions.Message);
                    continue;
                }

                var positionsByTicket = openPositions.Positions.ToDictionary(position => position.Ticket);
                foreach (var pending in journal.Orders.Where(order =>
                             order.Ticket is null && (order.Status is "pending" or "unknown")))
                {
                    var expectedComment = BuildOrderComment(pending);
                    var recovered = openPositions.Positions.FirstOrDefault(position =>
                        position.Magic == 234567 && position.Comment.Contains(expectedComment, StringComparison.Ordinal));
                    if (recovered is null)
                        continue;

                    var updated = pending with { Status = "accepted", Ticket = recovered.Ticket, Detail = "MT5 позицията е възстановена от журнала след рестарт." };
                    if (journal.Save(updated))
                    {
                        actionLog.Write("order_recovered_after_restart", pending.Source, pending.Origin == "manual", new
                        {
                            pending.Id,
                            pending.TakeProfitIndex,
                            ticket = recovered.Ticket,
                            recovered.Comment
                        });
                    }
                }

                foreach (var order in journal.Orders.Where(order => order.Status == "accepted" && order.Ticket is not null))
                {
                    if (!positionsByTicket.TryGetValue(order.Ticket!.Value, out var position))
                        continue;
                    await TryMoveToBreakEvenAsync(order, position, policySettings.Current, stoppingToken);
                }

                var now = DateTimeOffset.UtcNow;
                if (now >= nextPerformanceScan)
                {
                    await RecordClosedOrdersAsync(openPositions.Positions, stoppingToken);
                    nextPerformanceScan = now.AddMinutes(1);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Automatic MT5 position monitoring failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static string BuildOrderComment(AutomaticMt5Order order)
    {
        var source = order.Source;
        var prefix = source.ChannelId == 0
            ? $"GD:{source.Key[^Math.Min(12, source.Key.Length)..]}"
            : $"TG:{source.MessageId}";
        return $"{prefix}:TP{order.TakeProfitIndex}";
    }

    private async Task TryMoveToBreakEvenAsync(
        AutomaticMt5Order order,
        Mt5OpenPosition position,
        AutomaticMt5RiskPolicy riskPolicy,
        CancellationToken cancellationToken)
    {
        if (order.EntryPrice is not { } entry || order.StopLoss <= 0m || position.StopLoss <= 0m)
            return;
        var riskDistance = Math.Abs(entry - order.StopLoss);
        if (riskDistance <= 0m)
            return;

        var isBuy = string.Equals(order.Side, "BUY", StringComparison.OrdinalIgnoreCase);
        var triggerDistance = riskDistance * riskPolicy.BreakEvenAtR;
        var triggerPrice = isBuy ? entry + triggerDistance : entry - triggerDistance;
        var reachedOneR = isBuy ? position.PriceCurrent >= triggerPrice : position.PriceCurrent <= triggerPrice;
        var canImproveStop = isBuy ? position.StopLoss < entry : position.StopLoss > entry;
        if (!reachedOneR || !canImproveStop)
            return;

        var result = await marketProvider.ModifyPositionStopLossAsync(position.Ticket, entry, cancellationToken);
        if (!result.Succeeded)
        {
            logger.LogWarning("Could not move automatic MT5 position {Ticket} to break even: {Message}", position.Ticket, result.Message);
            return;
        }

        actionLog.Write("break_even_applied", order.Source, order.Origin == "manual", new
        {
            order.Id,
            order.Ticket,
            order.TakeProfitIndex,
            entry,
            triggerPrice,
            position.PriceCurrent
        });
    }

    private async Task RecordClosedOrdersAsync(
        IReadOnlyList<Mt5OpenPosition> openPositions,
        CancellationToken cancellationToken)
    {
        var openTickets = openPositions.Select(position => position.Ticket).ToHashSet();
        var candidates = journal.Orders
            .Where(order => order.Status == "accepted" && order.Ticket is not null && !openTickets.Contains(order.Ticket.Value))
            .ToArray();
        if (candidates.Length == 0)
            return;

        var dealsResult = await marketProvider.GetRecentDealsAsync(null, 90, cancellationToken);
        if (!dealsResult.Available)
        {
            logger.LogWarning("Automatic MT5 performance scan skipped: {Message}", dealsResult.Message);
            return;
        }

        foreach (var order in candidates)
        {
            var ticket = order.Ticket!.Value;
            var matchingDeals = dealsResult.Deals.Where(deal => deal.PositionId == ticket).ToArray();
            var exitDeals = matchingDeals.Where(deal =>
                deal.Entry.StartsWith("OUT", StringComparison.OrdinalIgnoreCase) ||
                deal.Entry.Equals("INOUT", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (exitDeals.Length == 0)
                continue;

            var realizedPnl = matchingDeals.Sum(deal => deal.Profit + deal.Commission + deal.Swap);
            var closedAt = exitDeals.Max(deal => deal.TimeUtc);
            var updated = order with
            {
                Status = "closed",
                RealizedPnl = realizedPnl,
                ClosedAtUtc = closedAt,
                Detail = realizedPnl >= 0m ? "Позицията е затворена с печалба." : "Позицията е затворена със загуба."
            };
            journal.Save(updated);
            actionLog.Write("performance_recorded", order.Source, order.Origin == "manual", new
            {
                order.Id,
                order.Ticket,
                order.Symbol,
                order.Side,
                order.Volume,
                order.RiskAmount,
                realizedPnl,
                closedAt
            });
        }
    }
}
