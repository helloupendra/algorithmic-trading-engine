package com.openfno.widget

import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Duration
import java.time.Instant

class CadenceTest {
    @Test fun `an open market refreshes every minute`() =
        assertEquals(Cadence.FAST, Cadence.next(Mocks.quotes("open"), Mocks.servedAt("open")))

    @Test fun `a weekend far from the open refreshes every half hour`() =
        assertEquals(Cadence.SLOW, Cadence.next(Mocks.quotes("weekend"), Mocks.servedAt("weekend")))

    @Test fun `close to the pre-open the next refresh lands on it`() {
        // Next open 09:15 IST Mon 30 Nov (03:45Z); pre-open 09:00 (03:30Z); 20 minutes before it.
        val now = Instant.parse("2026-11-30T03:10:00Z")
        assertEquals(Duration.ofMinutes(20), Cadence.next(Mocks.quotes("weekend"), now))
    }

    @Test fun `an evening while GIFT Nifty trades refreshes every minute`() =
        assertEquals(Cadence.FAST, Cadence.next(Mocks.quotes("evening"), Mocks.servedAt("evening")))

    @Test fun `a refused key is not asked about every minute`() =
        assertEquals(Cadence.SLOW, Cadence.next(Mocks.quotes("open"), Mocks.servedAt("open"), rejected = true))

    @Test fun `with nothing yet it tries again soon`() =
        assertEquals(Cadence.FAST, Cadence.next(null, Instant.parse("2026-11-29T04:35:00Z")))
}
