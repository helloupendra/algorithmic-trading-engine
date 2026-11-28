package com.openfno.widget

import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

class FormatTest {
    @Test fun `prices use Indian grouping and two decimals`() {
        assertEquals("25,607.20", Format.price(25607.2))
        assertEquals("12,34,567.89", Format.price(1234567.891))
        assertEquals("999.50", Format.price(999.5))
        assertEquals("—", Format.price(null))
    }

    @Test fun `a negative price carries a true minus sign`() = assertEquals("−5.00", Format.price(-5.0))

    @Test fun `percent moves are signed and coloured by their sign`() {
        assertEquals(Move("−1.07%", Tone.DOWN), Format.percent(-1.0749))
        assertEquals(Move("+0.42%", Tone.UP), Format.percent(0.42))
        assertEquals(Move("0.00%", Tone.FLAT), Format.percent(0.004))
        assertEquals(Move("—", Tone.FLAT), Format.percent(null))
    }

    @Test fun `times are shown in IST whatever the phone's zone`() {
        assertEquals("15:29", Format.clock(Instant.parse("2026-11-27T09:59:00Z")))
        assertEquals("Fri 27 Nov, 15:29 IST", Format.stamp(Instant.parse("2026-11-27T09:59:00Z")))
    }
}
