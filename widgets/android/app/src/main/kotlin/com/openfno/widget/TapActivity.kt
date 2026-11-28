package com.openfno.widget

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Bundle

/** A widget tap: ask for fresh prices and open the console. Never shown itself. */
class TapActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        Refresh.now(applicationContext)
        runCatching { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(CONSOLE))) }
        finish()
    }

    companion object {
        const val CONSOLE = "https://openfno.com"
    }
}
