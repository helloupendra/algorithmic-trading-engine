package com.openfno.widget

import java.io.File
import java.time.Instant

/** The sample answers the debug build ships (src/debug/assets/mock), one per market state. */
object Mocks {
    fun body(name: String): String = File("src/debug/assets/mock/$name.json").readText()

    fun quotes(name: String): Quotes = Quotes.parse(body(name))

    /** When the sample answer was made: the widget treats it as just fetched. */
    fun servedAt(name: String): Instant = Instant.parse(Regex("\"serverUtc\"\\s*:\\s*\"([^\"]+)\"").find(body(name))!!.groupValues[1])
}
