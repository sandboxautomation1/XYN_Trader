// TradingView Lightweight Charts™. See https://www.tradingview.com/ and the chart page attribution.
window.setupCheckChart = (() => {
    let chart;
    let candleSeries;
    let markerController;
    let resizeObserver;
    let chartElement;
    let currentTimeframe;
    let patternSeries = [];
    let priceLines = [];
    let libraryPromise;

    const toTimestamp = value => Math.floor(new Date(value).getTime() / 1000);
    const colors = {
        background: "#fbfcf9",
        grid: "#e9ede7",
        text: "#687568",
        green: "#81b84c",
        red: "#e56f67",
        gold: "#d2a84e",
        neutral: "#83918a"
    };

    function ensureLibrary() {
        if (window.LightweightCharts) return Promise.resolve();
        if (libraryPromise) return libraryPromise;
        libraryPromise = new Promise((resolve, reject) => {
            const script = document.createElement("script");
            script.src = "https://cdn.jsdelivr.net/npm/lightweight-charts@5.0.9/dist/lightweight-charts.standalone.production.js";
            script.crossOrigin = "anonymous";
            script.onload = () => resolve();
            script.onerror = () => reject(new Error("TradingView Lightweight Charts CDN не отговори."));
            document.head.appendChild(script);
        });
        return libraryPromise;
    }

    function create(element) {
        if (!window.LightweightCharts) {
            throw new Error("TradingView Lightweight Charts не е зареден.");
        }
        chartElement = element;
        chart = window.LightweightCharts.createChart(element, {
            autoSize: true,
            width: element.clientWidth,
            height: 440,
            layout: {
                background: { type: "solid", color: colors.background },
                textColor: colors.text,
                fontFamily: "Inter, Segoe UI, sans-serif",
                attributionLogo: true
            },
            grid: {
                vertLines: { color: colors.grid },
                horzLines: { color: colors.grid }
            },
            rightPriceScale: {
                borderColor: colors.grid,
                scaleMargins: { top: 0.12, bottom: 0.12 }
            },
            timeScale: {
                borderColor: colors.grid,
                timeVisible: true,
                secondsVisible: false,
                rightOffset: 4,
                barSpacing: 8,
                minBarSpacing: 2
            },
            crosshair: {
                vertLine: { color: "#a5b09f", labelBackgroundColor: "#687568" },
                horzLine: { color: "#a5b09f", labelBackgroundColor: "#687568" }
            },
            localization: {
                locale: "bg-BG",
                timeFormatter: time => new Intl.DateTimeFormat("bg-BG", {
                    timeZone: "UTC", day: "2-digit", month: "short", hour: "2-digit", minute: "2-digit"
                }).format(new Date(Number(time) * 1000)),
                priceFormatter: price => Number(price).toLocaleString("bg-BG", {
                    minimumFractionDigits: 2, maximumFractionDigits: 2
                })
            }
        });
        candleSeries = chart.addSeries(window.LightweightCharts.CandlestickSeries, {
            upColor: colors.green,
            downColor: colors.red,
            borderUpColor: colors.green,
            borderDownColor: colors.red,
            wickUpColor: colors.green,
            wickDownColor: colors.red,
            priceLineVisible: false,
            lastValueVisible: true
        });
        if (window.ResizeObserver) {
            resizeObserver = new ResizeObserver(entries => {
                const box = entries[0]?.contentRect;
                if (box && chart) chart.resize(Math.max(320, Math.floor(box.width)), Math.max(320, Math.floor(box.height)));
            });
            resizeObserver.observe(element);
        }
    }

    function clearOverlays() {
        if (markerController) markerController.setMarkers([]);
        for (const series of patternSeries) chart.removeSeries(series);
        patternSeries = [];
        for (const line of priceLines) candleSeries.removePriceLine(line);
        priceLines = [];
    }

    function drawLevels(levels, risk, currentPrice) {
        const typeColors = {
            support: colors.green,
            resistance: colors.red,
            psychological: colors.gold
        };
        const visibleLevels = [...(levels || [])]
            .filter(level => level.isNear)
            .sort((a, b) => Math.abs(a.price - currentPrice) - Math.abs(b.price - currentPrice))
            .slice(0, 9);
        for (const level of visibleLevels) {
            const color = typeColors[level.kind] || colors.neutral;
            priceLines.push(candleSeries.createPriceLine({
                price: level.price,
                color,
                lineWidth: 1,
                lineStyle: level.kind === "psychological" ? window.LightweightCharts.LineStyle.Dotted : window.LightweightCharts.LineStyle.Dashed,
                axisLabelVisible: true,
                title: level.name
            }));
        }

        if (risk?.entry != null) {
            const planLines = [
                [risk.entry, "Вход", "#62766b"],
                [risk.stopLoss, "SL", colors.red],
                [risk.takeProfit, "TP", colors.green]
            ];
            for (const [price, title, color] of planLines) {
                if (price == null) continue;
                priceLines.push(candleSeries.createPriceLine({
                    price,
                    color,
                    lineWidth: title === "Вход" ? 1 : 2,
                    lineStyle: title === "Вход" ? window.LightweightCharts.LineStyle.Dotted : window.LightweightCharts.LineStyle.Solid,
                    axisLabelVisible: true,
                    title
                }));
            }
        }
    }

    function drawPatterns(patterns) {
        const markers = [];
        const uniqueMarkers = new Set();
        for (const pattern of patterns || []) {
            for (const line of pattern.lines || []) {
                const color = line.color || colors.gold;
                const series = chart.addSeries(window.LightweightCharts.LineSeries, {
                    color,
                    lineWidth: 2,
                    lineStyle: line.style === "dashed" ? window.LightweightCharts.LineStyle.Dashed : window.LightweightCharts.LineStyle.Solid,
                    crosshairMarkerVisible: false,
                    lastValueVisible: false,
                    priceLineVisible: false,
                    title: line.label || pattern.name
                });
                series.setData([
                    { time: toTimestamp(line.startUtc), value: line.startPrice },
                    { time: toTimestamp(line.endUtc), value: line.endPrice }
                ]);
                patternSeries.push(series);
            }
            for (const point of pattern.points || []) {
                const time = toTimestamp(point.timeUtc);
                const key = `${time}:${point.label}:${pattern.id}`;
                if (uniqueMarkers.has(key)) continue;
                uniqueMarkers.add(key);
                const isBuy = point.direction === "BUY";
                const isSell = point.direction === "SELL";
                markers.push({
                    time,
                    position: isBuy ? "belowBar" : "aboveBar",
                    color: isBuy ? colors.green : isSell ? colors.red : colors.gold,
                    shape: point.isSignal ? (isBuy ? "arrowUp" : "arrowDown") : "circle",
                    text: point.label || pattern.name
                });
            }
        }
        markers.sort((a, b) => a.time - b.time);
        markerController = window.LightweightCharts.createSeriesMarkers(candleSeries, markers);
    }

    async function render(elementId, report) {
        const element = document.getElementById(elementId);
        if (!element || !report?.candles?.length) return;
        await ensureLibrary();
        if (!chart || chartElement !== element) {
            if (chart) chart.remove();
            resizeObserver?.disconnect();
            create(element);
            currentTimeframe = null;
        }

        const visibleRange = currentTimeframe === report.timeframe ? chart.timeScale().getVisibleLogicalRange() : null;
        clearOverlays();
        candleSeries.setData(report.candles.map(candle => ({
            time: toTimestamp(candle.timeUtc),
            open: candle.open,
            high: candle.high,
            low: candle.low,
            close: candle.close
        })));
        drawLevels(report.levels, report.risk, report.currentPrice || 0);
        drawPatterns(report.patterns);
        if (report.currentPrice != null) {
            priceLines.push(candleSeries.createPriceLine({
                price: report.currentPrice,
                color: "#657e9a",
                lineWidth: 1,
                lineStyle: window.LightweightCharts.LineStyle.Dotted,
                axisLabelVisible: true,
                title: "Текуща цена"
            }));
        }

        if (visibleRange && currentTimeframe === report.timeframe) {
            chart.timeScale().setVisibleLogicalRange(visibleRange);
        } else {
            chart.timeScale().fitContent();
        }
        currentTimeframe = report.timeframe;
    }

    function dispose() {
        resizeObserver?.disconnect();
        resizeObserver = null;
        chart?.remove();
        chart = null;
        candleSeries = null;
        markerController = null;
        chartElement = null;
        currentTimeframe = null;
        patternSeries = [];
        priceLines = [];
    }

    return { render, dispose };
})();
