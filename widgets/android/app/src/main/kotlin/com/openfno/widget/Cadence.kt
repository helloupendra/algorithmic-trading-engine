package com.openfno.widget

import java.time.Duration
import java.time.Instant

/** How long to wait before the next refresh. Why these numbers: README.md, "Refresh cadence". */
object Cadence {
    val FAST: Duration = Duration.ofMinutes(1)
    val SLOW: Duration = Duration.ofMinutes(30)

    /** Pre-open starts 15 minutes before the session (09:00 IST for a 09:15 open). */
    private val PREOPEN_LEAD: Duration = Duration.ofMinutes(15)

    /**
     * [quotes]: the last good answer, if any. [rejected]: the server refused the key,
     * so asking every minute would only be refused again.
     */
    fun next(quotes: Quotes?, now: Instant, rejected: Boolean = false): Duration {
        if (rejected) return SLOW
        if (quotes == null || isFast(quotes, now)) return FAST
        val untilPreopen = preopen(quotes)?.let { Duration.between(now, it) } ?: SLOW
        return minOf(SLOW, untilPreopen).coerceAtLeast(FAST)
    }

    /** Prices move: the session and its pre-open, an evening while GIFT Nifty trades, or a session that should have begun. */
    private fun isFast(quotes: Quotes, now: Instant): Boolean {
        val moving = when (quotes.state) {
            MarketState.OPEN, MarketState.PREOPEN -> true
            MarketState.EVENING -> quotes.gift?.live == true
            MarketState.WEEKEND, MarketState.HOLIDAY -> false
        }
        return moving || preopen(quotes)?.let { !now.isBefore(it) } == true
    }

    private fun preopen(quotes: Quotes): Instant? = quotes.nextOpenUtc?.minus(PREOPEN_LEAD)
}
