// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import java.util.jar.JarFile
import java.util.zip.ZipFile
import org.gradle.api.tasks.compile.JavaCompile
import org.gradle.api.tasks.bundling.AbstractArchiveTask

plugins {
    `java-library`
    jacoco
    id("com.diffplug.spotless") version "8.12.0"
    id("net.ltgt.errorprone") version "5.2.0"
}

group = "software.amazon.elasticache"
version = providers.gradleProperty("releaseVersion").getOrElse("0.0.1")

val releasePublishing = providers.gradleProperty("releasePublishing").isPresent

java {
    sourceCompatibility = JavaVersion.VERSION_1_8
    targetCompatibility = JavaVersion.VERSION_1_8
    if (!releasePublishing) {
        withSourcesJar()
        withJavadocJar()
    }
}

repositories {
    mavenCentral()
}

val awsSdkVersion = providers.gradleProperty("awsSdkVersion")
val awsSdkRuntimeVersion = providers.gradleProperty("awsSdkRuntimeVersion")

spotless {
    java {
        target("src/**/*.java")
        importOrder()
        removeUnusedImports()
        trimTrailingWhitespace()
        endWithNewline()
        googleJavaFormat("1.22.0").reflowLongStrings()
        leadingSpacesToTabs(2)
        leadingTabsToSpaces(4)
    }
}

sourceSets {
    test {
        resources {
            srcDir("../shared")
            include("protocol-vectors.json", "sdk-request-cases.json")
        }
    }
}

dependencies {
    implementation("com.fasterxml.jackson.core:jackson-databind:2.23.1")
    implementation("dev.cel:compiler:0.16.0")
    implementation("dev.cel:runtime:0.16.0")
    // IamAuthTokenProvider.newTokenManager() returns a toolkit type, so consumers compile against it.
    api("software.amazon.elasticache:developer-toolkit-elasticache:1.0.0")

    // AWS SDK v2 for the IAM toolkit and ExecutionInterceptor integration.
    // The compatibility workflow overrides this to test both an older and the latest SDK.
    api(platform("software.amazon.awssdk:bom:${awsSdkVersion.getOrElse("2.55.6")}"))
    api("software.amazon.awssdk:auth")
    api("software.amazon.awssdk:regions")
    api("software.amazon.awssdk:sdk-core")
    api("software.amazon.awssdk:aws-core")
    api("software.amazon.awssdk:http-client-spi")
    implementation("software.amazon.awssdk:http-auth-spi")
    implementation("software.amazon.awssdk:identity-spi")
    implementation("software.amazon.awssdk:http-auth-aws")
    implementation("software.amazon.awssdk:apache-client")
    implementation("software.amazon.awssdk:netty-nio-client")

    errorprone("com.google.errorprone:error_prone_core:2.54.0")

    // Optional: for testing with real SDK clients
    testImplementation("software.amazon.awssdk:dynamodb")

    testImplementation("org.bouncycastle:bcpkix-jdk18on:1.87") // MockTlsServer certificates
    testImplementation("org.junit.jupiter:junit-jupiter:5.14.5")
    testRuntimeOnly("org.junit.platform:junit-platform-launcher")
}

// The sync compatibility test compiles against the current SDK, then models an application whose
// dependency management supplies an older SDK at runtime.
if (awsSdkRuntimeVersion.isPresent) {
    configurations.named("testRuntimeClasspath") {
        resolutionStrategy.eachDependency {
            if (requested.group == "software.amazon.awssdk") {
                useVersion(awsSdkRuntimeVersion.get())
                because("the awsSdkRuntimeVersion property tests sync runtime compatibility")
            }
        }
    }
}

val examplesSourceSet = sourceSets.create("examples") {
    java.srcDir("examples")
    resources {
        srcDir("examples")
        include("META-INF/**")
    }
    compileClasspath += sourceSets.main.get().output + configurations.runtimeClasspath.get()
    runtimeClasspath += output + compileClasspath
}

dependencies {
    add(examplesSourceSet.implementationConfigurationName, platform("software.amazon.awssdk:bom:${providers.gradleProperty("awsSdkVersion").getOrElse("2.55.6")}"))
    add(examplesSourceSet.implementationConfigurationName, "software.amazon.awssdk:dynamodb")
    // Resolves `login_session` profiles created by `aws login`.
    add(examplesSourceSet.runtimeOnlyConfigurationName, "software.amazon.awssdk:signin")
    // signin pulls in slf4j-api with no backend, which prints a warning at startup.
    add(examplesSourceSet.runtimeOnlyConfigurationName, "org.slf4j:slf4j-nop:2.0.20")
}

// The live tests run against a real cache and DynamoDB table, so only `liveTest` runs them.
// `test` and `build` never see this source set, but `check` compiles it.
val liveTestSourceSet = sourceSets.create("liveTest") {
    java.srcDir("src/liveTest/java")
    compileClasspath += sourceSets.main.get().output + configurations.runtimeClasspath.get()
    // The examples output carries TunnelResolverProvider and its META-INF/services entry.
    runtimeClasspath += output + compileClasspath + examplesSourceSet.runtimeClasspath
}

dependencies {
    add(liveTestSourceSet.implementationConfigurationName, platform("software.amazon.awssdk:bom:${providers.gradleProperty("awsSdkVersion").getOrElse("2.55.6")}"))
    add(liveTestSourceSet.implementationConfigurationName, "software.amazon.awssdk:dynamodb")
    add(liveTestSourceSet.implementationConfigurationName, "org.junit.jupiter:junit-jupiter:5.14.5")
    add(liveTestSourceSet.runtimeOnlyConfigurationName, "org.junit.platform:junit-platform-launcher")
}

fun parseEnvLines(text: String): Map<String, String> =
    text.lineSequence()
        .map { it.trim() }
        .filter { it.isNotEmpty() && !it.startsWith("#") && it.contains("=") }
        .associate { line ->
            val separator = line.indexOf('=')
            line.substring(0, separator).trim() to
                line.substring(separator + 1).trim().removeSurrounding("\"").removeSurrounding("'")
        }

fun registerE2eExample(name: String, mainClassName: String, taskDescription: String) =
    tasks.register<JavaExec>(name) {
        group = "application"
        description = taskDescription
        dependsOn(examplesSourceSet.classesTaskName)
        classpath = examplesSourceSet.runtimeClasspath
        mainClass.set(mainClassName)

        // TunnelResolverProvider uses the JDK 18+ resolver SPI.
        javaLauncher.set(javaToolchains.launcherFor {
            languageVersion.set(JavaLanguageVersion.of(21))
        })

        doFirst {
            // TunnelResolverProvider reads ELASTICACHE_CACHE_HOST and ELASTICACHE_TUNNEL_HOST
            // and resolves only the cache host to the tunnel, so STS, SSO, and
            // DynamoDB keep resolving normally.
            val dotenv = rootProject.file("../.env")
            val dotenvValues = if (dotenv.isFile) parseEnvLines(dotenv.readText()) else emptyMap()
            dotenvValues.forEach { (key, value) ->
                if (System.getenv(key).isNullOrEmpty()) {
                    environment(key, value)
                }
            }
        }
    }

registerE2eExample(
    "runLocalE2eExample",
    "software.amazon.elasticache.integrations.examples.LocalE2e",
    "Runs the live ElastiCache Integrations DynamoDB example with the sync client.",
)
registerE2eExample(
    "runLocalE2eAsyncExample",
    "software.amazon.elasticache.integrations.examples.LocalE2eAsync",
    "Runs the live ElastiCache Integrations DynamoDB example with the async client.",
)

tasks.named("check") {
    dependsOn(examplesSourceSet.classesTaskName, liveTestSourceSet.classesTaskName)
}

tasks.withType<JavaCompile>().configureEach {
    if (JavaVersion.current().isJava9Compatible) {
        options.release.set(8)
        // JDK 21 warns that release 8 is obsolete. Java 8 output is a supported target.
        options.compilerArgs.add("-Xlint:-options")
    }
}

tasks.jar {
    manifest {
        attributes("Automatic-Module-Name" to "software.amazon.elasticache.integrations")
    }
    from("../LICENSE") {
        into("META-INF")
        rename { "LICENSE" }
    }
    from("../NOTICE") {
        into("META-INF")
        rename { "NOTICE" }
    }
}

// With -PreleasePublishing, sourcesJar is registered in afterEvaluate, so tasks.named would fail here.
tasks.withType<Jar>().configureEach {
    if (name == "sourcesJar") {
        from("../LICENSE") {
            into("META-INF")
            rename { "LICENSE" }
        }
        from("../NOTICE") {
            into("META-INF")
            rename { "NOTICE" }
        }
    }
}

tasks.withType<AbstractArchiveTask>().configureEach {
    isPreserveFileTimestamps = false
    isReproducibleFileOrder = true
}

// The examples are not shipped, so they can use the JDK 18+ resolver SPI.
tasks.named<JavaCompile>(examplesSourceSet.compileJavaTaskName) {
    options.release.set(21)
}

tasks.named<JavaCompile>(liveTestSourceSet.compileJavaTaskName) {
    options.release.set(21)
}

// Gradle itself runs on JDK 21. Pass -PtestJavaVersion=<n> to run the tests on another
// installed JDK, which is how CI covers every supported Java version.
val testJavaVersion = providers.gradleProperty("testJavaVersion")

// CI runs the cross-client tests tagged "alignment" in their own job. Pass
// -PtestIncludeTags=alignment or -PtestExcludeTags=alignment to select them.
val testIncludeTags = providers.gradleProperty("testIncludeTags")
val testExcludeTags = providers.gradleProperty("testExcludeTags")

tasks.test {
    useJUnitPlatform {
        if (testIncludeTags.isPresent) includeTags(testIncludeTags.get())
        if (testExcludeTags.isPresent) excludeTags(testExcludeTags.get())
    }
    if (testJavaVersion.isPresent) {
        javaLauncher.set(javaToolchains.launcherFor {
            languageVersion.set(JavaLanguageVersion.of(testJavaVersion.get().toInt()))
        })
    }
    finalizedBy(tasks.jacocoTestReport)
}

// Runs the tests tagged "live" against a real ElastiCache cache and DynamoDB table. A missing
// ELASTICACHE_CACHE_HOST or ELASTICACHE_CACHE_NAME fails the run. See DEVELOPER.md.
tasks.register<Test>("liveTest") {
    group = "verification"
    description = "Runs the live tests against a real ElastiCache cache and DynamoDB table."
    testClassesDirs = liveTestSourceSet.output.classesDirs
    classpath = liveTestSourceSet.runtimeClasspath
    useJUnitPlatform {
        includeTags("live")
    }
    // TunnelResolverProvider uses the JDK 18+ resolver SPI.
    javaLauncher.set(javaToolchains.launcherFor {
        languageVersion.set(JavaLanguageVersion.of(21))
    })
    // Running this task means the caller expects a cache, so a missing variable fails the build
    // with one message. LiveSettings makes the same check for runs outside Gradle.
    doFirst {
        val missing = listOf("ELASTICACHE_CACHE_HOST", "ELASTICACHE_CACHE_NAME")
            .filter { System.getenv(it).isNullOrEmpty() }
        if (missing.isNotEmpty()) {
            throw GradleException("set ${missing.joinToString(" and ")} to run the live tests")
        }
    }
    // The result depends on the cache, not on the inputs Gradle can see.
    outputs.upToDateWhen { false }
    // The live tests alone cannot reach the coverage gate.
    extensions.configure<JacocoTaskExtension> {
        isEnabled = false
    }
    testLogging {
        events("failed", "skipped")
        exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.SHORT
    }
}

tasks.jacocoTestReport {
    reports {
        xml.required.set(true)
        html.required.set(true)
    }
}

if (releasePublishing) {
    if (!JavaVersion.current().isJava11Compatible) {
        throw GradleException("Release publishing requires JDK 11 or newer")
    }
    apply(from = "release.gradle.kts")
}

val sourcesJarTaskName = "sourcesJar"
val javadocJarTaskName = if (releasePublishing) "plainJavadocJar" else "javadocJar"

// Rounded down to the nearest 5 from the 2026-10-01 baseline (line 85.9%, branch 72.8%).
tasks.jacocoTestCoverageVerification {
    violationRules {
        rule {
            limit {
                counter = "LINE"
                minimum = "0.85".toBigDecimal()
            }
            limit {
                counter = "BRANCH"
                minimum = "0.70".toBigDecimal()
            }
        }
    }
}

tasks.check {
    dependsOn(tasks.jacocoTestCoverageVerification)
}

val verifyJars = tasks.register("verifyJars") {
    description = "Check that the main, sources, and Javadoc JARs contain the expected entries"
    dependsOn(tasks.jar, sourcesJarTaskName, javadocJarTaskName)
    inputs.file(tasks.jar.flatMap { it.archiveFile })
    inputs.file(providers.provider {
        tasks.named<AbstractArchiveTask>(sourcesJarTaskName).get().archiveFile.get().asFile
    })
    inputs.file(providers.provider {
        tasks.named<AbstractArchiveTask>(javadocJarTaskName).get().archiveFile.get().asFile
    })
    doLast {
        val jars = mapOf(
            tasks.jar.get().archiveFile.get().asFile to listOf(
                "software/amazon/elasticache/integrations/session/ElastiCacheIntegrationsClient.class",
                "META-INF/LICENSE",
                "META-INF/NOTICE"
            ),
            tasks.named<AbstractArchiveTask>(sourcesJarTaskName).get().archiveFile.get().asFile to
                listOf(
                    "software/amazon/elasticache/integrations/session/ElastiCacheIntegrationsClient.java",
                    "META-INF/LICENSE",
                    "META-INF/NOTICE"
                ),
            tasks.named<AbstractArchiveTask>(javadocJarTaskName).get().archiveFile.get().asFile to
                listOf("index.html")
        )
        jars.forEach { (jarFile, expected) ->
            ZipFile(jarFile).use { zip ->
                expected.forEach { entry ->
                    check(zip.getEntry(entry) != null) { "${jarFile.name} is missing $entry" }
                }
            }
        }
        // The IAM toolkit is a Maven Central dependency, so the main JAR must not carry a copy.
        ZipFile(tasks.jar.get().archiveFile.get().asFile).use { zip ->
            val toolkitEntries = zip.entries().asSequence()
                .map { it.name }
                .filter { it.startsWith("software/amazon/elasticache/auth/") }
                .toList()
            check(toolkitEntries.isEmpty()) { "Main JAR contains IAM toolkit classes: $toolkitEntries" }
        }
        JarFile(tasks.jar.get().archiveFile.get().asFile).use { jar ->
            val moduleName = jar.manifest?.mainAttributes?.getValue("Automatic-Module-Name")
            check(moduleName == "software.amazon.elasticache.integrations") {
                "Main JAR Automatic-Module-Name is $moduleName"
            }
        }
    }
}

tasks.check {
    dependsOn(verifyJars)
}

tasks.register("printVersion") {
    description = "Print the Maven publication version"
    doLast {
        println(project.version)
    }
}
