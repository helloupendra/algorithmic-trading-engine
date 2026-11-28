package com.openfno.widget

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Duration

class WidgetViewTest {
    private fun view(name: String, age: Duration = Duration.ZERO): WidgetView {
        val at = Mocks.servedAt(name)
        return WidgetView.of(Mocks.quotes(name), at, at.plus(age))
    }

    @Test fun `a weekend shows the week's change and line, and the chip instead of a dot`() {
        val v = view("weekend")
        assertFalse(v.live)
        assertEquals("Fri close", v.label)
        assertEquals(Move("−0.75%", Tone.DOWN), v.rows[0].move)
        assertTrue(v.rows.all { it.week })
        assertTrue(v.rows[0].line!!.dots)
        assertNull(v.gift)
    }

    @Test fun `an evening keeps the day's change and adds GIFT Nifty as the live row`() {
        val v = view("evening")
        assertEquals(Move("−1.07%", Tone.DOWN), v.rows[0].move)
        assertFalse(v.rows[0].week)
        assertEquals("25,684.50", v.gift!!.price)
        assertTrue(v.gift!!.dot)
    }

    @Test fun `an open market with fresh quotes is live and shows no chip`() {
        val v = view("open")
        assertTrue(v.live)
        assertNull(v.label)
        assertNull(v.gift)
    }

    @Test fun `quotes that stopped arriving lose the dot and show when they were read`() {
        val v = view("open", Duration.ofMinutes(5))
        assertFalse(v.live)
        assertNotNull(v.label)
        assertTrue(v.label!!.matches(Regex("\\d\\d:\\d\\d")))
    }

    @Test fun `a long holiday name gives way to Holiday where it does not fit`() {
        val v = view("holiday")
        assertEquals("Holiday", v.label(10))
        assertEquals("Guru Nanak Jayanti", v.label(30))
    }

    @Test fun `no state ever says closed`() {
        for (name in listOf("open", "evening", "weekend", "holiday")) {
            val v = view(name, Duration.ofMinutes(5))
            val words = listOfNotNull(v.label, v.gift?.name) + v.rows.flatMap { listOf(it.name, it.move.text) }
            assertFalse(name, words.any { it.contains("closed", ignoreCase = true) })
        }
    }
}
