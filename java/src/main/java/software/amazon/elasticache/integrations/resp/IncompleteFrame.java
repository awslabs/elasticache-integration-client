// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.resp;

/**
 * Thrown by {@link RespCodec#decode} when the buffer holds only a partial frame (need more bytes).
 * It is not an {@code ElastiCacheIntegrationsError}, because it is a flow-control signal.
 */
public class IncompleteFrame extends Exception {
    private final long neededEnd;

    /**
     * Create a signal that more bytes are needed, when the decoder does not know how many.
     *
     * @param message the detail message
     */
    public IncompleteFrame(String message) {
        this(message, 0);
    }

    /**
     * Create a signal that more bytes are needed, and the index the frame ends at.
     *
     * @param message the detail message
     * @param neededEnd the index just past the frame's last byte in the decoded array, so a reader
     *     can wait for that many bytes before it decodes again
     */
    public IncompleteFrame(String message, long neededEnd) {
        super(message);
        this.neededEnd = neededEnd;
    }

    /**
     * Get the index just past the frame's last byte in the decoded array, once the decoder knows it.
     *
     * @return the index, or 0 when the decoder does not know yet
     */
    public long getNeededEnd() {
        return neededEnd;
    }
}
