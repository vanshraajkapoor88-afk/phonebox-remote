package net.oxog.phonebox.deskpanel

import android.content.Context
import android.content.Intent
import org.json.JSONArray
import org.json.JSONObject

/**
 * Lists and launches any installed app on the phone using Android's PackageManager.
 */
object AppLauncherManager {
    data class InstalledApp(val pkg: String, val label: String)

    fun listLaunchableApps(context: Context): List<InstalledApp> {
        val pm = context.packageManager
        val intent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        return pm.queryIntentActivities(intent, 0)
            .mapNotNull { info ->
                val pkg = info.activityInfo?.packageName ?: return@mapNotNull null
                val label = runCatching { info.loadLabel(pm).toString() }.getOrDefault(pkg)
                InstalledApp(pkg, label)
            }
            .distinctBy { it.pkg }
            .sortedBy { it.label.lowercase() }
    }

    fun listAsJson(context: Context): JSONArray {
        val arr = JSONArray()
        for (app in listLaunchableApps(context)) {
            arr.put(JSONObject().put("pkg", app.pkg).put("label", app.label))
        }
        return arr
    }

    fun launchApp(context: Context, packageName: String): Pair<Boolean, String> {
        val pkg = packageName.trim()
        if (pkg.isEmpty()) return false to "Missing package name."
        val pm = context.packageManager
        val launchIntent = pm.getLaunchIntentForPackage(pkg)
            ?: return false to "App '$pkg' has no launchable activity."
        launchIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED)
        return try {
            context.startActivity(launchIntent)
            true to "Launched $pkg"
        } catch (e: Exception) {
            false to "Could not launch $pkg: ${e.message}"
        }
    }
}
