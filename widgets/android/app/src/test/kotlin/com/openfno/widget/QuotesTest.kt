package com.openfno.widget

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class QuotesTest {
    @Test fun `a weekend answer reads every field a widget draws`() {
        val q = Mocks.quotes("weekend")
        assertEquals(MarketState.WEEKEND, q.state)
        assertEquals("Fri close", q.chip)
        assertEquals(listOf("NIFTY 50", "BANK NIFTY", "SENSEX"), q.indices.map { it.name })
        assertEquals(25607.2, q.indices[0].price!!, 1e-9)
        assertEquals(-0.75, q.indices[0].weekChangePercent!!, 1e-9)
        assertEquals(5, q.indices[0].week.size)
        assertNull(q.gift)
    }

    @Test fun `a holiday answer carries the holiday's name`() =
        assertEquals("Guru Nanak Jayanti", Mocks.quotes("holiday").holidayName)

    @Test fun `an evening answer carries GIFT Nifty`() {
        val gift = Mocks.quotes("evening").gift!!
        assertEquals(25684.5, gift.price!!, 1e-9)
        assertEquals(true, gift.live)
    }

    @Test fun `a state this build does not know reads as an evening`() =
        assertEquals(MarketState.EVENING, MarketState.parse("auction"))

    @Test(expected = Exception::class)
    fun `a body that breaks the contract is refused`() {
        Quotes.parse("""{"state":"open"}""")
    }
}
