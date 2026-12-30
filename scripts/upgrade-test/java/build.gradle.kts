// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// Compiles the live tests of a checkout against a client version from Maven Central, for
// scripts/upgrade-test/java.sh. The checkout's own build compiles them against the client source.
//
// -PclientVersion   The client version to test, for example 1.1.0-rc.1.
// -PliveTestDir     The checkout's java/src/liveTest/java directory.
// -PawsSdkVersion   The AWS SDK for Java version that the checkout's build uses.

plugins {
    java
}

val clientVersion = providers.gradleProperty("clientVersion").get()
val liveTestDir = providers.gradleProperty("liveTestDir").get()
val awsSdkVersion = providers.gradleProperty("awsSdkVersion").get()

repositories {
    mavenCentral()
}

java {
    toolchain {
        languageVersion.set(JavaLanguageVersion.of(21))
    }
}

sourceSets {
    test {
        java.setSrcDirs(listOf(liveTestDir))
    }
}

dependencies {
    testImplementation("software.amazon.elasticache:aws-elasticache-integration-client:$clientVersion")
    testImplementation(platform("software.amazon.awssdk:bom:$awsSdkVersion"))
    testImplementation("software.amazon.awssdk:dynamodb")
    testImplementation("software.amazon.awssdk:apache-client")
    testImplementation("software.amazon.awssdk:netty-nio-client")
    testImplementation("org.junit.jupiter:junit-jupiter:5.14.5")
    testRuntimeOnly("org.junit.platform:junit-platform-launcher")
}

tasks.test {
    useJUnitPlatform {
        includeTags("live")
    }
    testLogging {
        events("passed", "failed")
        exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL
    }
    // The result depends on the cache, not on the inputs Gradle can see.
    outputs.upToDateWhen { false }
    doFirst {
        val jarName = "aws-elasticache-integration-client-$clientVersion.jar"
        val jar = classpath.files.singleOrNull { it.name == jarName }
            ?: throw GradleException("expected $jarName on the test classpath")
        println("testing $jar")
    }
}
