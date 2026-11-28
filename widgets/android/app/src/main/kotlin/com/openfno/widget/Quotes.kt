package com.openfno.widget

import org.json.JSONArray
import org.json.JSONObject
import java.time.Instant

/** The market's state, as GET /api/widget/quotes names it (docs/widget-api.md). */
enum class MarketState(private val wire: String) {
    OPEN("open"),
    PREOPEN("preopen"),
    EVENING("evening"),
    WEEKEND("weekend"),
    HOLIDAY("holiday");

    companion object {
        /** A state this build does not know reads as an evening: the last close, no live dot. */
        fun parse(value: String?): MarketState = entries.firstOrNull { it.wire == value } ?: EVENING
    }
}

data class IndexQuote(
    val name: String,
    val price: Double?,
    val changePercent: Double?,
    val previousClose: Double?,
    val weekChangePercent: Double?,
    val updatedUtc: Instant?,
    val live: Boolean,
    /** Closes every five minutes through the session, oldest first. */
    val intraday: List<Double>,
    /** Session closes from the previous week's last close to the session on show. */
    val week: List<Double>,
)

data class GiftQuote(
    val name: String,
    val price: Double?,
    val changePercent: Double?,
    val live: Boolean,
)

/** One answer from the server: only the fields a widget draws. */
data class Quotes(
    val state: MarketState,
    val chip: String?,
    val holidayName: String?,
    val nextOpenUtc: Instant?,
    val indices: List<IndexQuote>,
    val gift: GiftQuote?,
) {
    companion object {
        /** Throws [org.json.JSONException] or [java.time.DateTimeException] on a body that breaks the contract. */
        fun parse(body: String): Quotes {
            val root = JSONObject(body)
            val indices = root.getJSONArray("indices")
            return Quotes(
                state = MarketState.parse(root.text("state")),
                chip = root.text("chip"),
                holidayName = root.text("holidayName"),
                nextOpenUtc = root.time("nextOpenUtc"),
                indices = (0 until indices.length()).map { index(indices.getJSONObject(it)) },
                gift = root.optJSONObject("gift")?.let(::gift),
            )
        }

        private fun index(o: JSONObject) = IndexQuote(
            name = o.text("name") ?: o.getString("key"),
            price = o.number("price"),
            changePercent = o.number("changePercent"),
            previousClose = o.number("previousClose"),
            weekChangePercent = o.number("weekChangePercent"),
            updatedUtc = o.time("updatedUtc"),
            live = o.optBoolean("live"),
            intraday = o.optJSONArray("intraday").numbers { getDouble(it) },
            week = o.optJSONArray("week").numbers { getJSONObject(it).getDouble("close") },
        )

        private fun gift(o: JSONObject) = GiftQuote(
            name = o.text("name") ?: "GIFT Nifty",
            price = o.number("price"),
            changePercent = o.number("changePercent"),
            live = o.optBoolean("live"),
        )

        private fun JSONObject.text(name: String): String? =
            if (isNull(name)) null else getString(name).takeIf { it.isNotBlank() }

        private fun JSONObject.number(name: String): Double? =
            if (isNull(name)) null else getDouble(name).takeUnless { it.isNaN() }

        private fun JSONObject.time(name: String): Instant? = text(name)?.let(Instant::parse)

        private inline fun JSONArray?.numbers(read: JSONArray.(Int) -> Double): List<Double> =
            if (this == null) emptyList() else (0 until length()).map { read(it) }
    }
}
