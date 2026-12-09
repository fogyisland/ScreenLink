package com.screenlink.android.ui

/**
 * 文件重名时不覆盖：`a.txt` 已存在就变成 `a (1).txt`、`a (2).txt`…
 *
 * 单独抽出来是为了能单测 —— 拼接扩展名的边界（无扩展名 / 多个点 / 隐藏文件）
 * 是最容易写错的地方，写错了就是**悄悄覆盖用户的文件**。
 *
 * 放成纯函数（[exists] 由调用方注入），这样不依赖文件系统也能断言。
 */
object UniqueName {

    /**
     * @param name 想要的文件名（`a.txt`）。
     * @param exists 判断「这个名字是否已被占用」。
     * @return 可用的文件名；1000 个候选都占满时返回原名的最后一个变体（极罕见）。
     */
    fun pick(name: String, exists: (String) -> Boolean): String {
        if (!exists(name)) return name

        val dot = name.lastIndexOf('.')
        // dot <= 0：没有扩展名（"a"），或本身就是隐藏文件（".bashrc"）——
        // 后者如果把点当分隔符，" (.bashrc (1)" 这种结果很荒唐。
        val stem = if (dot > 0) name.substring(0, dot) else name
        val ext = if (dot > 0) name.substring(dot) else ""

        for (i in 1 until 1000) {
            val candidate = "$stem ($i)$ext"
            if (!exists(candidate)) return candidate
        }
        return "$stem (999)$ext"
    }
}
