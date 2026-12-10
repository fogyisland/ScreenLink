package com.screenlink.android

import android.content.Context
import android.net.Uri
import android.provider.DocumentsContract
import android.util.Log
import java.io.File
import java.io.InputStream

/**
 * PC 端「浏览平板文件」的路径解析。
 *
 * 协议里传输的是**相对路径**（`recv/相册/a.jpg`、`saf/Download/a.pdf`），
 * 而不是 `/storage/emulated/0/...` 这种绝对路径 —— 原因有两个：
 *
 *   1. 绝对路径在 Android 11+ 上本来就读不到（分区存储），就算给了也必须走 SAF；
 *   2. Windows 端不该知道、也不该依赖平板的存储布局（换台机器路径就变了）。
 *
 * 相对路径的第一段是「根」的 id：
 *   * `sdcard` —— **整个内置存储**（`/storage/emulated/0`）。需要「所有文件访问」
 *     权限（MANAGE_EXTERNAL_STORAGE）。没授权时这个根不会出现。
 *   * `recv` —— App 自己的接收目录（`getExternalFilesDir(null)`），
 *     也就是「电脑发来的」文件所在的目录，普通 `File` 就能读，不需要任何权限；
 *   * `saf`  —— 用户在「手机上的」页签里选的文件夹（SAF 树），
 *     只能通过 `DocumentsContract` 逐级查，但能覆盖相册 / 下载 / U 盘等任意位置。
 *
 * ⚠️ 只有 `recv` 和 `saf` 是不够的（2026-12-10 改）：
 *    `recv` 里**只有电脑自己发过去的文件**，`saf` 要用户先在平板上手动选一个文件夹。
 *    绝大多数用户从没选过 → PC 端"平板上的文件"里只有 recv，
 *    看起来就是「读不到东西」（平板上明明有 159 个条目）。
 *    所以现在优先给 `sdcard` 根，把整块存储都摊给 PC 看。
 *
 * 相对路径为空 = 只列根，不列目录内容。
 */
class FileBrowser(private val context: Context) {

    /** 一个可浏览的根（PC 端下拉 / 面包屑的第一级）。 */
    class Root(val id: String, val name: String)

    /** 目录里的一个条目。 */
    class Entry(val name: String, val size: Long, val isDir: Boolean, val mtime: Long)

    /** 打开成功的结果：真实文件名 + 可读流（调用方负责关闭）。 */
    class Opened(val name: String, val size: Long, val stream: InputStream)

    private companion object {
        const val TAG = "FileBrowser"

        /** 整个内置存储的根 id（需要「所有文件访问」）。 */
        const val ROOT_SDCARD = "sdcard"

        /** App 接收目录的根 id。 */
        const val ROOT_RECV = "recv"

        /** 用户选的 SAF 文件夹的根 id。 */
        const val ROOT_SAF = "saf"

        const val PREFS = "screenlink"
        const val KEY_SAF_TREE = "safTree"
    }

    /**
     * 平板上有哪些根可以浏览。
     *
     * 顺序有意为之：整个存储 → 接收目录 → 用户选的文件夹。
     * 「整个存储」排第一，因为那才是用户想找东西的地方。
     */
    fun roots(): List<Root> {
        val out = ArrayList<Root>(3)
        if (hasAllFilesAccess()) {
            out.add(Root(ROOT_SDCARD, context.getString(R.string.files_root_sdcard)))
        }
        out.add(Root(ROOT_RECV, context.getString(R.string.files_root_recv)))
        if (safTreeUri() != null) {
            out.add(Root(ROOT_SAF, context.getString(R.string.files_root_saf)))
        }
        return out
    }

    /**
     * 有没有「所有文件访问」（MANAGE_EXTERNAL_STORAGE）。
     *
     * Android 11+ 上这是读整个 /sdcard 的唯一办法 —— READ_EXTERNAL_STORAGE
     * 在这种场景下只给媒体类文件，PDF/zip/apk 之类的读不到。
     */
    fun hasAllFilesAccess(): Boolean =
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R)
            android.os.Environment.isExternalStorageManager()
        else
            context.checkSelfPermission(android.Manifest.permission.READ_EXTERNAL_STORAGE) ==
                android.content.pm.PackageManager.PERMISSION_GRANTED

    /** 用户选的 SAF 树（没选过 / 授权失效就是 null）。 */
    fun safTreeUri(): Uri? {
        val raw = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getString(KEY_SAF_TREE, null) ?: return null
        return runCatching { Uri.parse(raw) }.getOrNull()
    }

    /**
     * 列一个目录。返回 null 表示路径非法 / 不存在（PC 端显示错误即可）。
     *
     * ⚠️ 会做磁盘 / SAF 查询，**必须在后台线程调** —— 几千个文件的目录要 1~2 秒。
     */
    fun list(relPath: String): List<Entry>? {
        val segs = splitPath(relPath) ?: return null
        if (segs.isEmpty()) return emptyList()

        return when (segs[0]) {
            ROOT_SDCARD -> listExternal(segs.drop(1))
            ROOT_RECV -> listLocal(segs.drop(1))
            ROOT_SAF -> listSaf(segs.drop(1))
            else -> null
        }
    }

    /**
     * 打开一个文件准备发送（PC 端请求下载时用）。
     *
     * 返回 null 表示路径非法 / 不存在 / 是目录。
     */
    fun open(relPath: String): Opened? {
        val segs = splitPath(relPath) ?: return null
        if (segs.size < 2) return null

        return when (segs[0]) {
            ROOT_SDCARD -> openExternal(segs.drop(1))
            ROOT_RECV -> openLocal(segs.drop(1))
            ROOT_SAF -> openSaf(segs.drop(1))
            else -> null
        }
    }

    // ---------------- 整个内置存储（普通 File + 所有文件访问） ----------------

    /** `/storage/emulated/0`。取不到就退回 `getExternalFilesDir` 的父级之外 —— 直接 null。 */
    private fun externalRoot(): File? =
        android.os.Environment.getExternalStorageDirectory()

    /**
     * 把相对路径拼到外部存储根上，并确认**没跑出根外面**。
     *
     * `splitPath` 已经拒掉了 `..`，这里再规范化一次并比对前缀 ——
     * 双保险（符号链接 / 拼接边界都能挡住）。
     */
    private fun resolveExternal(tail: List<String>): File? {
        val root = externalRoot() ?: return null
        var f = root
        for (seg in tail) f = File(f, seg)

        return try {
            val rootCanon = root.canonicalFile
            val fileCanon = f.canonicalFile
            val rootPath = rootCanon.path
            val filePath = fileCanon.path
            if (filePath == rootPath || filePath.startsWith(rootPath + File.separator)) fileCanon
            else null
        } catch (e: Exception) {
            Log.w(TAG, "规范化外部路径失败: ${e.message}")
            null
        }
    }

    private fun listExternal(tail: List<String>): List<Entry>? {
        if (!hasAllFilesAccess()) return null
        val dir = resolveExternal(tail) ?: return null
        if (!dir.isDirectory) return null

        val files = dir.listFiles() ?: return emptyList()
        return files
            .filter {
                // 隐藏目录不列（.thumbnails 之类），但用户自己的点文件也别藏 ——
                // 这里只挡 Android 目录里那些纯内部的东西
                it.name != "quit.flag" && !it.name.startsWith(".recv-") && !it.name.endsWith(".part")
            }
            .map {
                Entry(
                    name = it.name,
                    size = if (it.isDirectory) 0 else it.length(),
                    isDir = it.isDirectory,
                    mtime = it.lastModified()
                )
            }
            .sortedWith(compareBy({ !it.isDir }, { it.name.lowercase() }))
    }

    private fun openExternal(tail: List<String>): Opened? {
        if (!hasAllFilesAccess()) return null
        val file = resolveExternal(tail) ?: return null
        if (!file.isFile) return null
        return try {
            Opened(file.name, file.length(), file.inputStream())
        } catch (e: Exception) {
            Log.w(TAG, "打开外部文件失败: ${e.message}")
            null
        }
    }

    // ---------------- 接收目录（普通 File） ----------------

    private fun recvDir(): File? = context.getExternalFilesDir(null)

    private fun listLocal(tail: List<String>): List<Entry>? {
        var dir = recvDir() ?: return null
        for (seg in tail) {
            // 接收目录里理论上不会有子目录，但真有了也照样进去
            dir = File(dir, seg)
        }
        if (!dir.isDirectory) return null

        val files = dir.listFiles() ?: return emptyList()
        return files
            .filter {
                // 内部标记文件 + 正在接收中的 .part 临时文件不给 PC 看
                it.name != "quit.flag" && !it.name.startsWith(".recv-") && !it.name.endsWith(".part")
            }
            .map {
                Entry(
                    name = it.name,
                    size = if (it.isDirectory) 0 else it.length(),
                    isDir = it.isDirectory,
                    mtime = it.lastModified()
                )
            }
            .sortedWith(compareBy({ !it.isDir }, { it.name.lowercase() }))
    }

    private fun openLocal(tail: List<String>): Opened? {
        var file = recvDir() ?: return null
        for (seg in tail) file = File(file, seg)
        if (!file.isFile) return null
        return try {
            Opened(file.name, file.length(), file.inputStream())
        } catch (e: Exception) {
            Log.w(TAG, "打开本地文件失败: ${e.message}")
            null
        }
    }

    // ---------------- SAF（DocumentsContract） ----------------

    /**
     * SAF 相对路径 → document id。
     *
     * SAF 没有「按路径取 id」的 API，只能从树根一级级往下按**显示名**找。
     * 目录层级通常很浅（相册 / Download 下一两层），这个代价可以接受。
     */
    private fun safDocIdFor(tail: List<String>): String? {
        val tree = safTreeUri() ?: return null
        var docId = runCatching { DocumentsContract.getTreeDocumentId(tree) }.getOrNull()
            ?: return null
        for (seg in tail) {
            docId = findChildDocId(tree, docId, seg) ?: return null
        }
        return docId
    }

    private fun findChildDocId(tree: Uri, parentDocId: String, name: String): String? {
        val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(tree, parentDocId)
        return try {
            context.contentResolver.query(
                childrenUri,
                arrayOf(
                    DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                    DocumentsContract.Document.COLUMN_DISPLAY_NAME
                ),
                null, null, null
            )?.use { c ->
                while (c.moveToNext()) {
                    if (c.getString(1) == name) return c.getString(0)
                }
                null
            }
        } catch (e: Exception) {
            Log.w(TAG, "SAF 找子项失败($name): ${e.message}")
            null
        }
    }

    private fun listSaf(tail: List<String>): List<Entry>? {
        val tree = safTreeUri() ?: return null
        val docId = safDocIdFor(tail) ?: return null
        val childrenUri = DocumentsContract.buildChildDocumentsUriUsingTree(tree, docId)
        val out = ArrayList<Entry>()
        try {
            context.contentResolver.query(
                childrenUri,
                arrayOf(
                    DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                    DocumentsContract.Document.COLUMN_MIME_TYPE,
                    DocumentsContract.Document.COLUMN_SIZE,
                    DocumentsContract.Document.COLUMN_LAST_MODIFIED
                ),
                null, null, null
            )?.use { c ->
                while (c.moveToNext()) {
                    val name = c.getString(0) ?: continue
                    val isDir = (c.getString(1) ?: "") == DocumentsContract.Document.MIME_TYPE_DIR
                    out.add(
                        Entry(
                            name = name,
                            size = if (isDir || c.isNull(2)) 0L else c.getLong(2),
                            isDir = isDir,
                            mtime = if (c.isNull(3)) 0L else c.getLong(3)
                        )
                    )
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "列 SAF 目录失败: ${e.message}")
            return null
        }
        return out.sortedWith(compareBy({ !it.isDir }, { it.name.lowercase() }))
    }

    private fun openSaf(tail: List<String>): Opened? {
        val tree = safTreeUri() ?: return null
        val docId = safDocIdFor(tail) ?: return null
        val uri = DocumentsContract.buildDocumentUriUsingTree(tree, docId)
        return try {
            val stream = context.contentResolver.openInputStream(uri) ?: return null
            // 大小尽量从描述符取（取不到就 0 = 对端只按 FileEnd 收尾）
            val size = runCatching {
                context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length }
            }.getOrNull() ?: 0L
            Opened(tail.lastOrNull() ?: "file", size, stream)
        } catch (e: Exception) {
            Log.w(TAG, "打开 SAF 文件失败: ${e.message}")
            null
        }
    }

    /**
     * 相对路径 → 段列表。空串 = 空列表（列根）。
     *
     * 任何一段非法（`..` / 含斜杠 / 空段）就整条路径拒掉。
     */
    fun splitPath(relPath: String): List<String>? = BrowsePath.split(relPath)
}

/**
 * 相对路径的安全解析（**纯函数**，不碰 Context / 磁盘，可以直接单测）。
 *
 * 协议里传的是跨端输入，必须当不可信处理：`..`、斜杠、空段一律拒掉，
 * 否则对端传 `recv/../../../data/data/...` 就能顺着 App 目录爬出去。
 *
 * 单独抽出来还有一个原因：`FileBrowser` 要 Context，
 * 在 JVM 单测里构造不出来（没有 Robolectric），安全规则就测不到了。
 */
object BrowsePath {

    /** 一段路径是否合法（不含 `.` / `..` / 斜杠 / NUL）。 */
    fun isSafeSegment(seg: String): Boolean =
        seg.isNotEmpty() && seg != "." && seg != ".." &&
            !seg.contains('/') && !seg.contains('\\') && !seg.contains('\u0000')

    /** 相对路径 → 段列表；非法返回 null，空串返回空列表。 */
    fun split(relPath: String): List<String>? {
        val trimmed = relPath.trim().trim('/')
        if (trimmed.isEmpty()) return emptyList()
        val segs = trimmed.split('/')
        for (seg in segs) if (!isSafeSegment(seg)) return null
        return segs
    }
}
