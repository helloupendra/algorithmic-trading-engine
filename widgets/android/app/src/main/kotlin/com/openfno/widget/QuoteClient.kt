package com.openfno.widget

import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL

/** GET /api/widget/quotes with the widget key. Blocking: call it off the main thread. */
object QuoteClient {
    private const val ENDPOINT = "https://openfno.com/api/widget/quotes"
    private const val TIMEOUT_MS = 8_000

    sealed interface Result {
        data class Ok(val body: String) : Result
        data object Rejected : Result
        data class Failed(val reason: String) : Result
    }

    fun fetch(key: String): Result {
        val connection = URL(ENDPOINT).openConnection() as HttpURLConnection
        return try {
            connection.connectTimeout = TIMEOUT_MS
            connection.readTimeout = TIMEOUT_MS
            connection.setRequestProperty("X-Widget-Key", key)
            connection.setRequestProperty("Accept", "application/json")
            when (val code = connection.responseCode) {
                HttpURLConnection.HTTP_OK -> Result.Ok(connection.inputStream.bufferedReader().use { it.readText() })
                HttpURLConnection.HTTP_UNAUTHORIZED -> Result.Rejected
                else -> Result.Failed("HTTP $code")
            }
        } catch (e: IOException) {
            Result.Failed(e.javaClass.simpleName)
        } finally {
            connection.disconnect()
        }
    }
}
