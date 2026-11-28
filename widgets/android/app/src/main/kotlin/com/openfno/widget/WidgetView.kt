package com.openfno.widget

import java.time.Duration
import java.time.Instant

/** A small price line: the values, the level they are measured from, and whether each point gets a dot. */
data class Line(val values: List<Double>, val base: Double, val dots: Boolean) {
    /** Points inside a [width]×[height] box (y grows down), the base always in range, as the mockups draw it. */
    fun plot(width: Float, height: Float, inset: Float): Plot {
        val lo = minOf(values.min(), base)
        val hi = maxOf(values.max(), base)
        val span = (hi - lo).takeIf { it > 0 } ?: 1.0
        val step = (width - 2 * inset) / (values.size - 1).coerceAtLeast(1)
        fun y(v: Double) = (inset + (hi - v) / span * (height - 2 * inset)).toFloat()
        return Plot(
            xs = FloatArray(values.size) { inset + it * step },
            ys = FloatArray(values.size) { y(values[it]) },
            baseY = y(base),
        )
    }
}

class Plot(val xs: FloatArray, val ys: FloatArray, val baseY: Float)

data class IndexRow(val name: String, val price: String, val move: Move, val week: Boolean, val line: Line?)

data class GiftRow(val name: String, val price: String, val move: Move, val dot: Boolean)

/**
 * Everything a widget draws, decided from the last good answer and how old it is.
 * The widgets never say "closed": a still market is a missing live dot and a chip.
 */
data class WidgetView(
    val rows: List<IndexRow>,
    /** Draw the live dot: the market is open and the quotes are fresh. */
    val live: Boolean,
    /** What stands where the live dot would: the chip, or the time of an open-market quote that has gone stale. */
    val label: String?,
    val holiday: Boolean,
    /** GIFT Nifty, on a weekday evening or before the open while it trades. */
    val gift: GiftRow?,
) {
    /** The label, or "Holiday" when the holiday's own name will not fit in [maxChars]. */
    fun label(maxChars: Int): String? =
        if (holiday && label != null && label.length > maxChars) HOLIDAY else label

    companion object {
        const val HOLIDAY = "Holiday"

        /** A refresh lands about once a minute while the market is open; past this the dot would lie. */
        val LIVE_FOR: Duration = Duration.ofMinutes(3)

        /** The contract calls GIFT Nifty live while its quote is under ten minutes old. */
        val GIFT_LIVE_FOR: Duration = Duration.ofMinutes(10)

        fun of(quotes: Quotes, fetchedAt: Instant, now: Instant): WidgetView {
            val age = Duration.between(fetchedAt, now)
            val state = quotes.state
            val byWeek = state == MarketState.WEEKEND || state == MarketState.HOLIDAY
            val live = state == MarketState.OPEN && quotes.indices.any { it.live } && age <= LIVE_FOR
            val label = when {
                live -> null
                state == MarketState.OPEN ->
                    Format.clock(quotes.indices.mapNotNull { it.updatedUtc }.maxOrNull() ?: fetchedAt)
                else -> quotes.chip ?: fallbackChip(quotes)
            }
            val gift = quotes.gift
                ?.takeIf { it.live && it.price != null }
                ?.takeIf { state == MarketState.EVENING || state == MarketState.PREOPEN }
                ?.let { GiftRow(it.name, Format.price(it.price), Format.percent(it.changePercent), age <= GIFT_LIVE_FOR) }
            return WidgetView(
                rows = quotes.indices.take(3).map { row(it, byWeek) },
                live = live,
                label = label,
                holiday = state == MarketState.HOLIDAY,
                gift = gift,
            )
        }

        private fun row(q: IndexQuote, byWeek: Boolean) = IndexRow(
            name = q.name,
            price = Format.price(q.price),
            move = Format.percent(if (byWeek) q.weekChangePercent else q.changePercent),
            week = byWeek,
            line = if (byWeek) {
                q.week.takeIf { it.size >= 2 }?.let { Line(it, it.first(), dots = true) }
            } else {
                q.intraday.takeIf { it.size >= 2 }?.let { Line(it, q.previousClose ?: it.first(), dots = false) }
            },
        )

        /** The server always sends a chip after hours; these only cover an answer without one. */
        private fun fallbackChip(quotes: Quotes) = when (quotes.state) {
            MarketState.HOLIDAY -> quotes.holidayName ?: HOLIDAY
            MarketState.PREOPEN -> "Pre-open"
            else -> "Close"
        }
    }
}
