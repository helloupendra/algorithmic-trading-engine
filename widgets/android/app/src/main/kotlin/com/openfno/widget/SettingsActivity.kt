package com.openfno.widget

import android.app.Activity
import android.graphics.Typeface
import android.os.Bundle
import android.text.InputType
import android.view.Gravity
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import kotlin.concurrent.thread

/**
 * The app's only screen: paste the widget key once, see whether the last refresh worked, and how
 * to put the widget on the home screen. Debug builds also switch to the sample answers.
 */
class SettingsActivity : Activity() {
    private lateinit var store: Store
    private lateinit var status: TextView
    private lateinit var keyField: EditText

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = Store(this)
        val pad = dp(20)
        val column = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, dp(32), pad, pad)
        }
        column.addView(text("OpenFNO", 26f, bold = true))
        column.addView(text("NIFTY 50, BANK NIFTY and SENSEX on your home screen.", 15f, color = R.color.ink_2))

        column.addView(text("Widget key", 13f, bold = true, top = 28))
        keyField = EditText(this).apply {
            hint = if (store.key != null) "Saved. Paste a new key to replace it" else "Paste the key for this phone"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
            isSingleLine = true
        }
        column.addView(keyField, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        column.addView(button("Save key") { save() })
        column.addView(button("Refresh now") { refresh() })

        status = text("", 14f, color = R.color.ink_2, top = 16)
        column.addView(status)

        column.addView(text("Add the widget", 13f, bold = true, top = 28))
        column.addView(text(
            "Press and hold an empty spot on the home screen, tap Widgets, find OpenFNO and drag the strip " +
                "(three indices) or the square onto the screen. Tap the widget to refresh it and open openfno.com.",
            14f, color = R.color.ink_2,
        ))

        if (BuildConfig.DEBUG) {
            column.addView(text("Sample answers (debug build)", 13f, bold = true, top = 28))
            listOf("open", "evening", "weekend", "holiday").forEach { name ->
                column.addView(button("Show $name") { useMock(name) })
            }
            column.addView(button("Use the server") { useMock(null) })
        }
        setContentView(ScrollView(this).apply { addView(column) })
    }

    override fun onResume() {
        super.onResume()
        showStatus()
    }

    private fun save() {
        val key = keyField.text.toString().trim()
        if (key.length < MIN_KEY_LENGTH) {
            status.text = "That is too short to be a widget key."
            return
        }
        store.key = key
        store.forget()
        keyField.text.clear()
        keyField.hint = "Saved. Paste a new key to replace it"
        refresh()
    }

    private fun useMock(name: String?) {
        store.mock = name
        store.forget()
        refresh()
    }

    /** Fetch once on a background thread, redraw the widgets, and say how it went. */
    private fun refresh() {
        status.text = "Checking…"
        thread(name = "openfno-check") {
            runCatching { Refresh.run(applicationContext) }
            Refresh.ensure(applicationContext)
            runOnUiThread { showStatus() }
        }
    }

    private fun showStatus() {
        val last = store.last()
        status.text = when {
            !store.hasSource -> "No key yet. Paste the key for this phone and tap Save key."
            store.failure == Failure.REJECTED -> "The server did not accept this key. Check it and save it again."
            store.failure == Failure.UNREACHABLE && last == null -> "Cannot reach openfno.com. Check the internet connection."
            store.failure == Failure.BAD_DATA -> "The server's answer could not be read. It will retry."
            last != null -> "Working. Prices read ${Format.stamp(last.fetchedAt)}" +
                (store.mock?.let { " (sample: $it)" } ?: "") + "."
            else -> "Saved. Prices will appear in a moment."
        }
    }

    private fun text(value: String, size: Float, bold: Boolean = false, color: Int = R.color.ink, top: Int = 6) =
        TextView(this).apply {
            text = value
            textSize = size
            setTextColor(getColor(color))
            if (bold) typeface = Typeface.DEFAULT_BOLD
            layoutParams = LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(top) }
        }

    private fun button(label: String, onClick: () -> Unit) = Button(this).apply {
        text = label
        isAllCaps = false
        gravity = Gravity.CENTER
        setOnClickListener { onClick() }
        layoutParams = LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(8) }
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private companion object {
        /** The server takes no key shorter than this (WidgetQuotes.MinKeyLength). */
        const val MIN_KEY_LENGTH = 24
    }
}
