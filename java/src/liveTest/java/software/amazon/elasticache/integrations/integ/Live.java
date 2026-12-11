// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import java.lang.annotation.ElementType;
import java.lang.annotation.Retention;
import java.lang.annotation.RetentionPolicy;
import java.lang.annotation.Target;
import org.junit.jupiter.api.Tag;
import org.junit.jupiter.api.extension.ExtendWith;

/**
 * Marks a class of live tests. {@code ./gradlew liveTest} runs the tests tagged {@code live}, and
 * {@link LiveExtension} supplies the {@code DynamoDbClient} or {@code DynamoDbAsyncClient} with
 * ElastiCache Integrations installed and the {@link LiveItems} of each test.
 */
@Target(ElementType.TYPE)
@Retention(RetentionPolicy.RUNTIME)
@Tag("live")
@ExtendWith(LiveExtension.class)
public @interface Live {}
