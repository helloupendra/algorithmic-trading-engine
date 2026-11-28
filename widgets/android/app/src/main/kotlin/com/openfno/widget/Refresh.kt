package com.openfno.widget

import android.app.job.JobInfo
import android.app.job.JobParameters
import android.app.job.JobScheduler
import android.app.job.JobService
import android.content.ComponentName
import android.content.Context
import android.os.PowerManager
import java.time.Duration
import java.time.Instant
import kotlin.concurrent.thread

/**
 * Keeps the widgets fresh with a chain of one-shot jobs, each scheduling the next.
 *
 * A job's delay runs on a non-waking alarm, so a sleeping phone is never woken for a price:
 * the overdue job runs the moment the screen comes back on. A job that finds the screen off
 * fetches nothing and simply waits again. Jobs also carry a network constraint and are allowed
 * the network in the background, where a plain broadcast receiver no longer is (Android 15+).
 */
object Refresh {
    private const val NEXT = 1
    private const val NOW = 2

    /** Refresh as soon as the network allows: a tap, a new widget, a new key. */
    fun now(context: Context) = schedule(context, NOW, Duration.ZERO)

    /** Starts the chain if nothing is pending, for instance after the app was force-stopped. */
    fun ensure(context: Context) {
        val jobs = context.getSystemService(JobScheduler::class.java)
        if (jobs.getPendingJob(NEXT) == null && jobs.getPendingJob(NOW) == null) now(context)
    }

    fun stop(context: Context) {
        val jobs = context.getSystemService(JobScheduler::class.java)
        jobs.cancel(NEXT)
        jobs.cancel(NOW)
    }

    internal fun next(context: Context, delay: Duration) = schedule(context, NEXT, delay)

    private fun schedule(context: Context, id: Int, delay: Duration) {
        val job = JobInfo.Builder(id, ComponentName(context, RefreshJob::class.java))
            .setRequiredNetworkType(JobInfo.NETWORK_TYPE_ANY)
            .setMinimumLatency(delay.toMillis())
            .setPersisted(true)
            .build()
        context.getSystemService(JobScheduler::class.java).schedule(job)
    }

    /** One refresh. Returns how long to wait for the next, or null when there is nothing to fetch with. */
    fun run(context: Context, now: Instant = Instant.now()): Duration? {
        val store = Store(context)
        val mock = store.mock
        val key = store.key
        val fetch: () -> QuoteClient.Result = when {
            mock != null -> { { mockAnswer(context, mock) } }
            key != null -> { { QuoteClient.fetch(key) } }
            else -> {
                Widgets.draw(context)
                return null
            }
        }
        // Nobody can see a widget with the screen off; the job that runs on wake-up fetches.
        if (context.getSystemService(PowerManager::class.java).isInteractive) {
            when (val result = fetch()) {
                is QuoteClient.Result.Ok ->
                    if (runCatching { Quotes.parse(result.body) }.isSuccess) store.saveGood(result.body, now)
                    else store.saveFailure(Failure.BAD_DATA, now)
                QuoteClient.Result.Rejected -> store.saveFailure(Failure.REJECTED, now)
                is QuoteClient.Result.Failed -> store.saveFailure(Failure.UNREACHABLE, now)
            }
            Widgets.draw(context, now)
        }
        return Cadence.next(store.last()?.quotes, now, rejected = store.failure == Failure.REJECTED)
    }

    /** Debug builds carry sample answers in assets/mock/ (src/debug); release builds have none. */
    private fun mockAnswer(context: Context, name: String): QuoteClient.Result =
        runCatching { context.assets.open("mock/$name.json").bufferedReader().use { it.readText() } }
            .fold({ QuoteClient.Result.Ok(it) }, { QuoteClient.Result.Failed("no mock $name") })
}

class RefreshJob : JobService() {
    override fun onStartJob(params: JobParameters): Boolean {
        thread(name = "openfno-refresh") {
            val delay = runCatching { Refresh.run(applicationContext) }.getOrDefault(Cadence.FAST)
            // Finish first: scheduling the same job id while it still runs would stop it.
            jobFinished(params, false)
            delay?.let { Refresh.next(applicationContext, it) }
        }
        return true
    }

    /** Stopped mid-fetch (the network went, say): let the system run it again. */
    override fun onStopJob(params: JobParameters): Boolean = true
}
