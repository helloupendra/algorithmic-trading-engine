package com.openfno.widget

import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale
import kotlin.math.abs

enum class Tone { UP, DOWN, FLAT }

/** A signed figure as it is drawn, and the colour it is drawn in. */
data class Move(val text: String, val tone: Tone)

/** Numbers and times the way the console writes them: Indian grouping, a true minus sign, IST. */
object Format {
    const val DASH = "—"
    private const val MINUS = '−'
    val IST: ZoneId = ZoneId.of("Asia/Kolkata")
    private val clock = DateTimeFormatter.ofPattern("HH:mm", Locale.ENGLISH).withZone(IST)
    private val stamp = DateTimeFormatter.ofPattern("EEE d MMM, HH:mm 'IST'", Locale.ENGLISH).withZone(IST)

    /** 25607.2 → "25,607.20", 1234567.891 → "12,34,567.89". */
    fun price(value: Double?): String = value?.let { indian(abs(it)).withSign(it) } ?: DASH

    /** −1.0749 → "−1.07%" in the down colour; anything that rounds to zero is "0.00%" and flat. */
    fun percent(value: Double?): Move {
        value ?: return Move(DASH, Tone.FLAT)
        val digits = fixed(abs(value))
        val tone = when {
            digits.all { it == '0' || it == '.' } -> Tone.FLAT
            value > 0 -> Tone.UP
            else -> Tone.DOWN
        }
        val sign = when (tone) { Tone.UP -> "+"; Tone.DOWN -> "$MINUS"; Tone.FLAT -> "" }
        return Move("$sign$digits%", tone)
    }

    /** "11:42", in IST whatever the phone's own zone. */
    fun clock(at: Instant): String = clock.format(at)

    /** "Sun 29 Nov, 11:42 IST". */
    fun stamp(at: Instant): String = stamp.format(at)

    private fun fixed(value: Double) = String.format(Locale.ROOT, "%.2f", value)

    private fun indian(value: Double): String {
        val text = fixed(value)
        val whole = text.substringBefore('.')
        if (whole.length <= 3) return text
        // The last three digits stand alone; every pair before them gets its own comma.
        val head = whole.dropLast(3).reversed().chunked(2).joinToString(",").reversed()
        return "$head,${whole.takeLast(3)}.${text.substringAfter('.')}"
    }

    private fun String.withSign(value: Double) =
        if (value < 0 && any { it in '1'..'9' }) "$MINUS$this" else this
}
